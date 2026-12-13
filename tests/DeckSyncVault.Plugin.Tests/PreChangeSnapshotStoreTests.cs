using System.IO.Compression;
using System.Text.Json;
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
	public async Task Creates_dated_snapshot_with_manifest_and_zero_excluded_files_or_secrets()
	{
		using var fixture = new MacroDeckFixtureBuilder()
			.WithStandardLayout(includeSecretsAndExcluded: true)
			.WithSupported312Migrations();

		var clock = new AdjustableTimeProvider(new DateTimeOffset(2026, 12, 11, 14, 30, 0, TimeSpan.Zero));
		var adapter = CreateAdapter(fixture, clock, out var store);
		using var _ = store;

		var result = await adapter.CreatePreChangeSnapshotAsync("before-sync");

		Assert.That(result.VerifiedZeroExclusions, Is.True);
		Assert.That(result.HostLatestMigrationId, Is.EqualTo(HostSchemaGuard.RequiredBaselineMigrationId));
		Assert.That(result.FileCount, Is.EqualTo(7));
		Assert.That(File.Exists(result.ArchiveFilePath), Is.True);
		Assert.That(File.Exists(result.ManifestFilePath), Is.True);
		Assert.That(Path.GetFileName(result.SnapshotDirectory), Does.StartWith("20261211T1430000000000Z_"));

		var manifestJson = await File.ReadAllTextAsync(result.ManifestFilePath);
		Assert.That(manifestJson, Does.Not.Contain("synthetic-pairing-secret"));
		Assert.That(manifestJson, Does.Not.Contain("synthetic-db-secret-value"));
		Assert.That(manifestJson, Does.Not.Contain("TESTSYNTHETICKEYDATA"));

		using var archive = ZipFile.OpenRead(result.ArchiveFilePath);
		var entryNames = archive.Entries.Select(static e => e.FullName).ToArray();
		Assert.That(entryNames, Has.None.Contains("keys/"));
		Assert.That(entryNames, Has.None.Contains("companion-app/"));
		Assert.That(entryNames, Has.None.Contains("secret-approvals"));
		Assert.That(entryNames, Has.None.Contains("icons/staging/"));
		Assert.That(entryNames, Has.None.Contains("database.db"));
		Assert.That(entryNames, Has.Member("data/profiles/78431ebb-0ebd-4767-86ca-3ba89997f6b0.json"));
	}

	[Test]
	public void Aborts_and_writes_no_snapshot_when_schema_guard_fails()
	{
		using var fixture = new MacroDeckFixtureBuilder()
			.WithStandardLayout()
			.WithSupported312Migrations()
			.WithDatabaseMigrations("20270201000000_UnsupportedFutureVersion");

		var adapter = CreateAdapter(fixture, TimeProvider.System, out var store);
		using var _ = store;

		Assert.ThrowsAsync<HostVersionMismatchException>(() => adapter.CreatePreChangeSnapshotAsync("should-abort"));

		var snapshotsDir = Path.Combine(fixture.PluginDataDirectory, "snapshots");
		Assert.That(Directory.Exists(snapshotsDir), Is.False);
	}

	[TestCase("scripts/leaked-key.py")]
	[TestCase("scripts/.env")]
	public void Cleans_up_staging_and_throws_when_syncable_script_or_dotenv_contains_secret_pattern(string relativePath)
	{
		using var fixture = new MacroDeckFixtureBuilder()
			.WithStandardLayout()
			.WithSupported312Migrations();

		fixture.WriteFileUnderData(
			relativePath,
			string.Concat("-----", "BEGIN RSA PRIVATE KEY-----\nTEST\n-----", "END RSA PRIVATE KEY-----"));

		var adapter = CreateAdapter(fixture, TimeProvider.System, out var store);
		using var _ = store;

		Assert.ThrowsAsync<SnapshotLeakDetectedException>(() => adapter.CreatePreChangeSnapshotAsync("leak-test"));

		var snapshotsDir = Path.Combine(fixture.PluginDataDirectory, "snapshots");
		Assert.That(Directory.Exists(snapshotsDir), Is.True);
		Assert.That(Directory.GetFileSystemEntries(snapshotsDir), Is.Empty);
	}

	[Test]
	public void Scans_large_text_files_above_two_megabytes_and_rejects_embedded_secrets()
	{
		using var fixture = new MacroDeckFixtureBuilder()
			.WithStandardLayout()
			.WithSupported312Migrations();

		var padding = new string('a', 2_200_000);
		var pem = string.Concat("-----", "BEGIN PRIVATE KEY-----\nTEST\n-----", "END PRIVATE KEY-----");
		fixture.WriteFileUnderData("scripts/large-script.py", $"{padding}\n{pem}\n");

		var adapter = CreateAdapter(fixture, TimeProvider.System, out var store);
		using var _ = store;

		Assert.ThrowsAsync<SnapshotLeakDetectedException>(() => adapter.CreatePreChangeSnapshotAsync("large-leak-test"));

		var snapshotsDir = Path.Combine(fixture.PluginDataDirectory, "snapshots");
		Assert.That(Directory.Exists(snapshotsDir), Is.True);
		Assert.That(Directory.GetFileSystemEntries(snapshotsDir), Is.Empty);
	}

	[Test]
	public async Task Enforces_max_retained_snapshots_limit_with_subsecond_ordering()
	{
		using var fixture = new MacroDeckFixtureBuilder()
			.WithStandardLayout()
			.WithSupported312Migrations();

		var clock = new AdjustableTimeProvider(new DateTimeOffset(2026, 12, 11, 10, 0, 0, TimeSpan.Zero));
		var adapter = CreateAdapter(fixture, clock, out var store, maxRetained: 2);
		using var _ = store;

		await adapter.CreatePreChangeSnapshotAsync("snap-1");
		clock.Advance(TimeSpan.FromMilliseconds(10));
		await adapter.CreatePreChangeSnapshotAsync("snap-2");
		clock.Advance(TimeSpan.FromMilliseconds(10));
		await adapter.CreatePreChangeSnapshotAsync("snap-3");

		var remaining = store.ListSnapshotDirectories();
		Assert.That(remaining, Has.Count.EqualTo(2));
		Assert.That(Path.GetFileName(remaining[0]), Does.StartWith("20261211T1000000200000Z_"));
		Assert.That(Path.GetFileName(remaining[1]), Does.StartWith("20261211T1000000100000Z_"));
	}

	[Test]
	public async Task Serializes_concurrent_snapshot_writes_and_retention_cleanup()
	{
		using var fixture = new MacroDeckFixtureBuilder()
			.WithStandardLayout()
			.WithSupported312Migrations();

		var adapter = CreateAdapter(fixture, TimeProvider.System, out var store, maxRetained: 2);
		using var _ = store;

		var tasks = Enumerable
			.Range(0, 6)
			.Select(i => adapter.CreatePreChangeSnapshotAsync($"concurrent-{i}"))
			.ToArray();

		await Task.WhenAll(tasks);

		var remaining = store.ListSnapshotDirectories();
		Assert.That(remaining, Has.Count.EqualTo(2));

		var snapshotsDir = Path.Combine(fixture.PluginDataDirectory, "snapshots");
		Assert.That(
			Directory.GetDirectories(snapshotsDir).Select(Path.GetFileName),
			Has.None.StartsWith(".staging-"));
	}

	[Test]
	public async Task Restore_aborts_before_mutating_target_when_mid_archive_sha256_is_corrupted()
	{
		using var fixture = new MacroDeckFixtureBuilder()
			.WithStandardLayout()
			.WithSupported312Migrations();

		var adapter = CreateAdapter(fixture, TimeProvider.System, out var store);
		using var _ = store;

		var snapshot = await adapter.CreatePreChangeSnapshotAsync("pre-corrupt");

		// Mutate the target data directory to a sentinel state so we can prove restore doesn't touch it.
		var targetProfilePath = Path.Combine(fixture.DataDirectory, "profiles", "78431ebb-0ebd-4767-86ca-3ba89997f6b0.json");
		var targetAutomationPath = Path.Combine(fixture.DataDirectory, "automations", "morning-routine.json");
		await File.WriteAllTextAsync(targetProfilePath, """{"sentinel":"profile-untouched"}""");
		await File.WriteAllTextAsync(targetAutomationPath, """{"sentinel":"automation-untouched"}""");
		var profileBytesBefore = await File.ReadAllBytesAsync(targetProfilePath);
		var automationBytesBefore = await File.ReadAllBytesAsync(targetAutomationPath);

		// Corrupt one entry inside payload.zip after the first entry while keeping valid JSON so INV-4 text scan passes.
		using (var archive = ZipFile.Open(snapshot.ArchiveFilePath, ZipArchiveMode.Update))
		{
			var targetEntry = archive.Entries.Last(static e => e.FullName.EndsWith(".json", StringComparison.Ordinal));
			var entryName = targetEntry.FullName;
			targetEntry.Delete();
			var replacement = archive.CreateEntry(entryName);
			await using var writer = new StreamWriter(replacement.Open());
			await writer.WriteAsync("""{"corrupted":true}""");
		}

		Assert.ThrowsAsync<InvalidDataException>(() =>
			store.RestoreSnapshotAsync(snapshot.SnapshotDirectory, fixture.DataDirectory));

		Assert.That(await File.ReadAllBytesAsync(targetProfilePath), Is.EqualTo(profileBytesBefore));
		Assert.That(await File.ReadAllBytesAsync(targetAutomationPath), Is.EqualTo(automationBytesBefore));
	}

	[Test]
	public async Task Restore_aborts_before_mutating_target_when_archive_contains_duplicate_entries()
	{
		using var fixture = new MacroDeckFixtureBuilder()
			.WithStandardLayout()
			.WithSupported312Migrations();

		var adapter = CreateAdapter(fixture, TimeProvider.System, out var store);
		using var _ = store;

		var snapshot = await adapter.CreatePreChangeSnapshotAsync("pre-dup");

		var targetProfilePath = Path.Combine(fixture.DataDirectory, "profiles", "78431ebb-0ebd-4767-86ca-3ba89997f6b0.json");
		await File.WriteAllTextAsync(targetProfilePath, """{"sentinel":"dup-untouched"}""");
		var profileBytesBefore = await File.ReadAllBytesAsync(targetProfilePath);

		// Rebuild payload.zip with a duplicate entry and drop another entry so raw entry count equals manifest count.
		var dupZipPath = Path.Combine(snapshot.SnapshotDirectory, "dup.zip");
		using (var original = ZipFile.OpenRead(snapshot.ArchiveFilePath))
		using (var rebuilt = ZipFile.Open(dupZipPath, ZipArchiveMode.Create))
		{
			var entries = original.Entries.ToArray();
			for (var i = 0; i < entries.Length - 1; i++)
			{
				var copy = rebuilt.CreateEntry(entries[i].FullName);
				await using var src = entries[i].Open();
				await using var dst = copy.Open();
				await src.CopyToAsync(dst);
			}

			// Add a duplicate of entries[0] to match manifest entry count.
			var duplicate = rebuilt.CreateEntry(entries[0].FullName);
			await using var dupSrc = entries[0].Open();
			await using var dupDst = duplicate.Open();
			await dupSrc.CopyToAsync(dupDst);
		}

		File.Move(dupZipPath, snapshot.ArchiveFilePath, overwrite: true);

		Assert.ThrowsAsync<InvalidDataException>(() =>
			store.RestoreSnapshotAsync(snapshot.SnapshotDirectory, fixture.DataDirectory));

		Assert.That(await File.ReadAllBytesAsync(targetProfilePath), Is.EqualTo(profileBytesBefore));
	}

	[Test]
	public async Task Retention_limit_protects_snapshot_referenced_by_unresolved_apply_journal()
	{
		using var fixture = new MacroDeckFixtureBuilder()
			.WithStandardLayout()
			.WithSupported312Migrations();

		var clock = new AdjustableTimeProvider(new DateTimeOffset(2026, 12, 12, 10, 0, 0, TimeSpan.Zero));
		var adapter = CreateAdapter(fixture, clock, out var store, maxRetained: 1);
		using var _ = store;

		var protectedSnapshot = await adapter.CreatePreChangeSnapshotAsync("snap-protected");

		// Plant an unresolved committing journal referencing the oldest snapshot.
		var stagingDir = Path.Combine(fixture.PluginDataDirectory, "apply-staging", "active123456");
		Directory.CreateDirectory(stagingDir);
		await File.WriteAllTextAsync(
			Path.Combine(stagingDir, StagedApplyCoordinator.JournalFileName),
			JsonSerializer.Serialize(new
			{
				formatVersion = 1,
				applyId = "active123456",
				snapshotId = protectedSnapshot.SnapshotId,
				snapshotDirectory = protectedSnapshot.SnapshotDirectory,
				hostRootDirectory = fixture.HostRootDirectory,
				targetDataDirectory = fixture.DataDirectory,
				status = "committing",
				startedAtUtc = clock.GetUtcNow(),
				updatedAtUtc = clock.GetUtcNow(),
				entries = Array.Empty<object>(),
			}));

		clock.Advance(TimeSpan.FromSeconds(1));
		var newerSnapshot = await adapter.CreatePreChangeSnapshotAsync("snap-newer");

		var remaining = store.ListSnapshotDirectories();
		Assert.Multiple(() =>
		{
			Assert.That(Directory.Exists(protectedSnapshot.SnapshotDirectory), Is.True);
			Assert.That(Directory.Exists(newerSnapshot.SnapshotDirectory), Is.True);
			Assert.That(remaining, Has.Count.EqualTo(2));
		});
	}

	private static HostStateAdapter CreateAdapter(
		MacroDeckFixtureBuilder fixture,
		TimeProvider timeProvider,
		out PreChangeSnapshotStore store,
		int maxRetained = 20)
	{
		var storageOptions = Options.Create(new HostStorageOptions
		{
			HostDataDirectoryOverride = fixture.HostRootDirectory,
			PluginDataDirectoryOverride = fixture.PluginDataDirectory,
			MaxRetainedSnapshots = maxRetained,
		});

		var resolver = new HostPathResolver(storageOptions, Options.Create(new PluginHostOptions()));
		var guard = new HostSchemaGuard(timeProvider);
		store = new PreChangeSnapshotStore(resolver, storageOptions, timeProvider);
		var logger = new LoggerConfiguration().CreateLogger();
		var auditLogger = new SyncAuditLogger(resolver, timeProvider, logger);
		var coordinator = new StagedApplyCoordinator(resolver, guard, store, auditLogger, timeProvider, logger);
		return new HostStateAdapter(resolver, guard, store, coordinator, auditLogger, logger);
	}
}
