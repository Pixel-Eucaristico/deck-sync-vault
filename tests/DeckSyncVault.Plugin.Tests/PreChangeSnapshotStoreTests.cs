using System.IO.Compression;
using DeckSyncVault.Plugin.HostStorage;
using MacroDeck.Plugin.Hosting;
using Microsoft.Extensions.Options;
using NUnit.Framework;
using Serilog;

namespace DeckSyncVault.Plugin.Tests;

[TestFixture]
public sealed class PreChangeSnapshotStoreTests
{
	private sealed class AdjustableTimeProvider(DateTimeOffset initialUtc) : TimeProvider
	{
		private DateTimeOffset _utcNow = initialUtc;

		public override DateTimeOffset GetUtcNow() => _utcNow;

		public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
	}

	[Test]
	public async Task Creates_dated_api_snapshot_with_manifest_and_zero_excluded_files_or_secrets()
	{
		using var fixture = new MacroDeckFixtureBuilder().WithStandardDeck();

		var clock = new AdjustableTimeProvider(new DateTimeOffset(2026, 12, 11, 14, 30, 0, TimeSpan.Zero));
		using var env = CreateAdapter(fixture, clock);

		var result = await env.Adapter.CreatePreChangeSnapshotAsync("before-sync");

		Assert.Multiple(() =>
		{
			Assert.That(result.VerifiedZeroExclusions, Is.True);
			Assert.That(result.HostContractVersion, Is.EqualTo(LiveMcpDeckApplier.SupportedContractVersion));
			// 1 profile + 1 script + 1 automation + 1 global variable (non-global script variable excluded!)
			Assert.That(result.FileCount, Is.EqualTo(4));
			Assert.That(File.Exists(result.ArchiveFilePath), Is.True);
			Assert.That(File.Exists(result.ManifestFilePath), Is.True);
			Assert.That(Path.GetFileName(result.SnapshotDirectory), Does.StartWith("20261211T1430000000000Z_"));
		});

		using var archive = ZipFile.OpenRead(result.ArchiveFilePath);
		var entryNames = archive.Entries.Select(static e => e.FullName).ToArray();
		Assert.Multiple(() =>
		{
			Assert.That(entryNames, Has.Member("data/profiles/78431ebb-0ebd-4767-86ca-3ba89997f6b0.json"));
			Assert.That(entryNames, Has.Member("data/scripts/toggle-mic.json"));
			Assert.That(entryNames, Has.Member("data/automations/morning-routine.json"));
			Assert.That(entryNames, Has.Member("data/variables/stream_mode.json"));
			Assert.That(entryNames, Has.None.Contains("var-script-local"));
			Assert.That(entryNames, Has.None.Contains("integration-data/"));
			Assert.That(entryNames, Has.None.Contains("database.db"));
		});
	}

	[Test]
	public void Aborts_and_writes_no_snapshot_when_contract_version_is_unsupported()
	{
		using var fixture = new MacroDeckFixtureBuilder().WithStandardDeck();
		fixture.McpServer.ContractVersion = "macrodeck-mcp/99";

		using var env = CreateAdapter(fixture, TimeProvider.System);

		Assert.ThrowsAsync<HostVersionMismatchException>(() => env.Adapter.CreatePreChangeSnapshotAsync("should-abort"));

		var snapshotsDir = Path.Combine(fixture.PluginDataDirectory, "snapshots");
		Assert.That(Directory.Exists(snapshotsDir), Is.False);
	}

	[Test]
	public void Rejects_capture_and_writes_no_snapshot_when_entity_contains_secret_pattern()
	{
		using var fixture = new MacroDeckFixtureBuilder().WithStandardDeck();
		var pem = string.Concat("-----", "BEGIN RSA PRIVATE KEY-----\nTEST\n-----", "END RSA PRIVATE KEY-----");
		fixture.McpServer.UpsertScript("leaked-key", "Leaked Key", description: pem);

		using var env = CreateAdapter(fixture, TimeProvider.System);

		Assert.ThrowsAsync<SnapshotLeakDetectedException>(() => env.Adapter.CreatePreChangeSnapshotAsync("leak-test"));

		var snapshotsDir = Path.Combine(fixture.PluginDataDirectory, "snapshots");
		Assert.That(Directory.Exists(snapshotsDir), Is.False);
	}

	[Test]
	public async Task Enforces_max_retained_snapshots_limit_with_subsecond_ordering()
	{
		using var fixture = new MacroDeckFixtureBuilder().WithStandardDeck();

		var clock = new AdjustableTimeProvider(new DateTimeOffset(2026, 12, 11, 10, 0, 0, TimeSpan.Zero));
		using var env = CreateAdapter(fixture, clock, maxRetained: 2);

		await env.Adapter.CreatePreChangeSnapshotAsync("snap-1");
		clock.Advance(TimeSpan.FromMilliseconds(10));
		await env.Adapter.CreatePreChangeSnapshotAsync("snap-2");
		clock.Advance(TimeSpan.FromMilliseconds(10));
		await env.Adapter.CreatePreChangeSnapshotAsync("snap-3");

		var remaining = env.Store.ListSnapshotDirectories();
		Assert.That(remaining, Has.Count.EqualTo(2));
		Assert.That(Path.GetFileName(remaining[0]), Does.StartWith("20261211T1000000200000Z_"));
		Assert.That(Path.GetFileName(remaining[1]), Does.StartWith("20261211T1000000100000Z_"));
	}

	[Test]
	public async Task Serializes_concurrent_snapshot_writes_and_retention_cleanup()
	{
		using var fixture = new MacroDeckFixtureBuilder().WithStandardDeck();

		using var env = CreateAdapter(fixture, TimeProvider.System, maxRetained: 2);

		var tasks = Enumerable
			.Range(0, 6)
			.Select(i => env.Adapter.CreatePreChangeSnapshotAsync($"concurrent-{i}"))
			.ToArray();

		await Task.WhenAll(tasks);

		var remaining = env.Store.ListSnapshotDirectories();
		Assert.That(remaining, Has.Count.EqualTo(2));

		var snapshotsDir = Path.Combine(fixture.PluginDataDirectory, "snapshots");
		Assert.That(
			Directory.GetDirectories(snapshotsDir).Select(Path.GetFileName),
			Has.None.StartsWith(".staging-"));
	}

	[Test]
	public async Task LoadSnapshotItems_rejects_corrupted_sha256_and_duplicate_entries()
	{
		using var fixture = new MacroDeckFixtureBuilder().WithStandardDeck();
		using var env = CreateAdapter(fixture, TimeProvider.System);

		var snapshot = await env.Adapter.CreatePreChangeSnapshotAsync("pre-corrupt");

		// Valid load succeeds.
		var (manifest, items) = await env.Store.LoadSnapshotItemsAsync(snapshot.SnapshotDirectory);
		Assert.That(manifest.SnapshotId, Is.EqualTo(snapshot.SnapshotId));
		Assert.That(items, Has.Count.EqualTo(4));

		// Corrupt one entry inside payload.zip while keeping valid JSON.
		using (var archive = ZipFile.Open(snapshot.ArchiveFilePath, ZipArchiveMode.Update))
		{
			var targetEntry = archive.Entries.Last(static e => e.FullName.EndsWith(".json", StringComparison.Ordinal));
			var entryName = targetEntry.FullName;
			targetEntry.Delete();
			var replacement = archive.CreateEntry(entryName);
			await using var writer = new StreamWriter(replacement.Open());
			await writer.WriteAsync("""{"corrupted":true}""");
		}

		Assert.ThrowsAsync<InvalidDataException>(() => env.Store.LoadSnapshotItemsAsync(snapshot.SnapshotDirectory));
	}

	private static AdapterEnv CreateAdapter(
		MacroDeckFixtureBuilder fixture,
		TimeProvider timeProvider,
		int maxRetained = 20)
	{
		var storageOptions = Options.Create(new HostStorageOptions
		{
			PluginDataDirectoryOverride = fixture.PluginDataDirectory,
			MaxRetainedSnapshots = maxRetained,
		});

		var resolver = new HostPathResolver(storageOptions, Options.Create(new PluginHostOptions()));
		var store = new PreChangeSnapshotStore(resolver, storageOptions, timeProvider);
		var logger = new LoggerConfiguration().CreateLogger();
		var auditLogger = new SyncAuditLogger(resolver, timeProvider, logger);
		var mcpCreds = new LocalMcpCredentials();
		mcpCreds.Update(FakeMacroDeckMcpServer.CreateDefaultCredentials());
		var applier = new LiveMcpDeckApplier(new RoutingHttpClientFactory(fixture.McpServer), mcpCreds, logger);
		var adapter = new HostStateAdapter(applier, store, auditLogger, timeProvider, logger);
		return new AdapterEnv(adapter, store, auditLogger);
	}

	private sealed record AdapterEnv(
		HostStateAdapter Adapter,
		PreChangeSnapshotStore Store,
		SyncAuditLogger AuditLogger) : IDisposable
	{
		public void Dispose()
		{
			Adapter.Dispose();
			Store.Dispose();
			AuditLogger.Dispose();
		}
	}
}
