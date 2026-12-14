using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DeckSyncVault.Plugin.HostStorage;
using DeckSyncVault.Plugin.Snapshots;
using MacroDeck.Plugin.Hosting;
using Microsoft.Extensions.Options;
using NUnit.Framework;
using Serilog.Core;

namespace DeckSyncVault.Plugin.Tests;

[TestFixture]
public sealed class CanonicalSnapshotPackagerTests
{
	private const string OriginHostWindows = "workstation-win";
	private static readonly DateTimeOffset FixedUtc = new(2026, 12, 12, 21, 15, 0, TimeSpan.Zero);

	[Test]
	public async Task Captures_live_api_entities_in_deterministic_order_excluding_non_global_variables_and_secrets()
	{
		using var fixture = new MacroDeckFixtureBuilder().WithStandardDeck();
		using var env = CreatePackager(fixture, new FixedTimeProvider(FixedUtc));

		var first = await env.Packager.CaptureFromHostAsync(OriginHostWindows, reason: "manual-backup");
		var second = await env.Packager.CaptureFromHostAsync(OriginHostWindows, reason: "manual-backup");

		Assert.Multiple(() =>
		{
			Assert.That(first.Manifest.FormatVersion, Is.EqualTo(CanonicalSnapshotManifest.CurrentFormatVersion));
			Assert.That(first.Manifest.OriginHostId, Is.EqualTo(OriginHostWindows));
			Assert.That(first.Manifest.HostSchemaVersion, Is.EqualTo(LiveMcpDeckApplier.SupportedContractVersion));
			Assert.That(first.Manifest.CreatedUtc, Is.EqualTo(FixedUtc));
			Assert.That(first.Manifest.Reason, Is.EqualTo("manual-backup"));
			Assert.That(first.Items, Has.Count.EqualTo(4));
			Assert.That(first.Manifest.PayloadSha256, Is.EqualTo(second.Manifest.PayloadSha256));
		});

		var paths = first.Items.Select(static i => i.RelativePathUnderData).ToArray();
		Assert.That(paths, Is.EqualTo(paths.OrderBy(static p => p, StringComparer.Ordinal).ToArray()));
		Assert.That(paths, Has.Member("profiles/78431ebb-0ebd-4767-86ca-3ba89997f6b0.json"));
		Assert.That(paths, Has.Member("scripts/toggle-mic.json"));
		Assert.That(paths, Has.Member("automations/morning-routine.json"));
		Assert.That(paths, Has.Member("variables/stream_mode.json"));
		Assert.That(paths, Has.None.Contains("var-script-local"));
		Assert.That(paths, Has.None.Contains("integration-data/"));

		foreach (var item in first.Items)
		{
			var expectedHash = Convert.ToHexStringLower(SHA256.HashData(item.Content.Span));
			Assert.That(item.Sha256, Is.EqualTo(expectedHash));
			Assert.That(item.SizeBytes, Is.EqualTo(item.Content.Length));
		}
	}

	[Test]
	public void Aborts_capture_with_version_mismatch_when_api_contract_is_unsupported()
	{
		using var fixture = new MacroDeckFixtureBuilder().WithStandardDeck();
		fixture.McpServer.ContractVersion = "macrodeck-mcp/2";

		using var env = CreatePackager(fixture, new FixedTimeProvider(FixedUtc));

		Assert.ThrowsAsync<HostVersionMismatchException>(() =>
			env.Packager.CaptureFromHostAsync(OriginHostWindows));
	}

	[Test]
	public void Rejects_capture_when_live_entity_contains_sensitive_secret_material()
	{
		using var fixture = new MacroDeckFixtureBuilder().WithStandardDeck();
		var syntheticToken = string.Concat("ghp_", new string('A', 36));
		fixture.McpServer.UpsertScript("accidental-secret", "Accidental", description: $"token={syntheticToken}");

		using var env = CreatePackager(fixture, new FixedTimeProvider(FixedUtc));

		Assert.ThrowsAsync<SnapshotLeakDetectedException>(() =>
			env.Packager.CaptureFromHostAsync(OriginHostWindows));
	}

	[TestCase("../keys/host-identity.pem")]
	[TestCase("keys/host-identity.pem")]
	[TestCase("companion-app/pairings.json")]
	[TestCase("database.db")]
	[TestCase("integration-data/app.macro-deck.system/audio.json")]
	[TestCase("profiles/secret-approvals/backfilled/approval.json")]
	[TestCase("icons/staging/pending.webp")]
	public void Rejects_build_with_excluded_or_traversal_path(string invalidPath)
	{
		Assert.ThrowsAsync<SnapshotLeakDetectedException>(() =>
			CanonicalSnapshotPackager.BuildFromItemsAsync(
				snapshotId: "20261212T211500Z-test0001",
				createdUtc: FixedUtc,
				originHostId: OriginHostWindows,
				hostSchemaVersion: LiveMcpDeckApplier.SupportedContractVersion,
				hostPlatform: "win-x64",
				rawItems: [(invalidPath, Encoding.UTF8.GetBytes("{\"ok\":true}"))]));
	}

	[Test]
	public void Rejects_build_with_duplicate_paths_differing_only_by_case()
	{
		Assert.ThrowsAsync<SnapshotFormatException>(() =>
			CanonicalSnapshotPackager.BuildFromItemsAsync(
				snapshotId: "20261212T211500Z-dup00001",
				createdUtc: FixedUtc,
				originHostId: OriginHostWindows,
				hostSchemaVersion: LiveMcpDeckApplier.SupportedContractVersion,
				hostPlatform: "win-x64",
				rawItems:
				[
					("scripts/ToggleMic.json", Encoding.UTF8.GetBytes("{}")),
					("scripts/togglemic.json", Encoding.UTF8.GetBytes("{}")),
				]));
	}

	[Test]
	public async Task Compressed_payload_round_trip_preserves_bytes_and_rejects_corrupted_item_sha256()
	{
		using var fixture = new MacroDeckFixtureBuilder().WithStandardDeck();
		using var env = CreatePackager(fixture, new FixedTimeProvider(FixedUtc));
		var captured = await env.Packager.CaptureFromHostAsync(OriginHostWindows);

		var compressed = CanonicalSnapshotPackager.SerializeCompressedPayload(captured);
		var restored = await CanonicalSnapshotPackager.DeserializeAndVerifyCompressedPayloadAsync(
			compressed,
			captured.Manifest.PayloadSha256);

		Assert.That(restored.Manifest.PayloadSha256, Is.EqualTo(captured.Manifest.PayloadSha256));
		Assert.That(restored.Items, Has.Count.EqualTo(captured.Items.Count));

		for (var i = 0; i < captured.Items.Count; i++)
		{
			Assert.That(restored.Items[i].RelativePathUnderData, Is.EqualTo(captured.Items[i].RelativePathUnderData));
			Assert.That(restored.Items[i].Sha256, Is.EqualTo(captured.Items[i].Sha256));
			Assert.That(restored.Items[i].Content.ToArray(), Is.EqualTo(captured.Items[i].Content.ToArray()));
		}

		var rawJson = DecompressGzipToString(compressed);
		using var doc = JsonDocument.Parse(rawJson);
		var firstBase64 = doc.RootElement.GetProperty("items")[0].GetProperty("contentBase64").GetString()!;
		var mutatedBytes = Convert.FromBase64String(firstBase64);
		mutatedBytes[0] ^= 0xFF;
		var tamperedJson = rawJson.Replace(firstBase64, Convert.ToBase64String(mutatedBytes), StringComparison.Ordinal);
		var tamperedCompressed = CompressGzip(Encoding.UTF8.GetBytes(tamperedJson));

		Assert.ThrowsAsync<SnapshotFormatException>(() =>
			CanonicalSnapshotPackager.DeserializeAndVerifyCompressedPayloadAsync(
				tamperedCompressed,
				captured.Manifest.PayloadSha256));
	}

	[Test]
	public void Rejects_deserialization_with_unsupported_format_version_or_corrupted_gzip()
	{
		Assert.ThrowsAsync<SnapshotFormatException>(() =>
			CanonicalSnapshotPackager.DeserializeAndVerifyCompressedPayloadAsync(
				Encoding.UTF8.GetBytes("not-gzip-data")));

		var unsupportedVersionJson = """{"manifest":{"formatVersion":99,"snapshotId":"s1","createdUtc":"2026-12-12T21:15:00Z","originHostId":"h1","hostSchemaVersion":"macrodeck-mcp/1","hostPlatform":"win-x64","items":[],"payloadSha256":"abc"},"items":[]}""";
		var compressed = CompressGzip(Encoding.UTF8.GetBytes(unsupportedVersionJson));

		Assert.ThrowsAsync<SnapshotFormatException>(() =>
			CanonicalSnapshotPackager.DeserializeAndVerifyCompressedPayloadAsync(compressed));
	}

	private static PackagerEnvironment CreatePackager(MacroDeckFixtureBuilder fixture, TimeProvider timeProvider)
	{
		var options = Options.Create(new HostStorageOptions
		{
			PluginDataDirectoryOverride = fixture.PluginDataDirectory,
		});
		var resolver = new HostPathResolver(options, Options.Create(new PluginHostOptions()));
		var snapshotStore = new PreChangeSnapshotStore(resolver, options, timeProvider);
		var auditLogger = new SyncAuditLogger(resolver, timeProvider, Logger.None);
		var mcpCreds = new LocalMcpCredentials();
		mcpCreds.Update(FakeMacroDeckMcpServer.CreateDefaultCredentials());
		var applier = new LiveMcpDeckApplier(new RoutingHttpClientFactory(fixture.McpServer), mcpCreds, Logger.None);
		var adapter = new HostStateAdapter(applier, snapshotStore, auditLogger, timeProvider, Logger.None);
		var packager = new CanonicalSnapshotPackager(adapter, timeProvider);
		return new PackagerEnvironment(packager, adapter, auditLogger, snapshotStore);
	}

	private sealed record PackagerEnvironment(
		CanonicalSnapshotPackager Packager,
		HostStateAdapter Adapter,
		SyncAuditLogger AuditLogger,
		PreChangeSnapshotStore SnapshotStore) : IDisposable
	{
		public void Dispose()
		{
			Adapter.Dispose();
			AuditLogger.Dispose();
			SnapshotStore.Dispose();
		}
	}

	private static string DecompressGzipToString(byte[] compressed)
	{
		using var input = new MemoryStream(compressed, writable: false);
		using var gzip = new GZipStream(input, CompressionMode.Decompress);
		using var reader = new StreamReader(gzip, Encoding.UTF8);
		return reader.ReadToEnd();
	}

	private static byte[] CompressGzip(byte[] plaintext)
	{
		using var output = new MemoryStream();
		using (var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true))
		{
			gzip.Write(plaintext, 0, plaintext.Length);
		}

		return output.ToArray();
	}

	private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
	{
		public override DateTimeOffset GetUtcNow() => utcNow;
	}
}
