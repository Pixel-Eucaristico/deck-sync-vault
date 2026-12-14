using System.Net;
using System.Text;
using System.Text.Json;
using DeckSyncVault.Plugin.Backups;
using DeckSyncVault.Plugin.HostStorage;
using DeckSyncVault.Plugin.Integration;
using DeckSyncVault.Plugin.Snapshots;
using MacroDeck.Plugin.Testing;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;

namespace DeckSyncVault.Plugin.Tests;

[TestFixture]
public sealed class GitHubRestoreTests
{
	private const string RecoveryKey = "owner-restore-vault-passphrase-2026";
	private const string WrongRecoveryKey = "wrong-restore-vault-passphrase-2026";
	private static readonly string SyntheticPat = string.Concat("github_pat_", new string('R', 44));
	private static readonly DateTimeOffset BaseUtc = new(2026, 12, 12, 22, 0, 0, TimeSpan.Zero);

	[Test]
	public async Task Lists_multiple_dated_github_snapshots_newest_first_with_origin_host_and_timestamp()
	{
		using var fixture = new MacroDeckFixtureBuilder().WithStandardDeck();

		var mockGitHub = new FakePrivateGitHubServer();
		await using var harness = CreateHarness(fixture, mockGitHub);
		await harness.InitializeIntegrationsAsync();

		var cipher = harness.Services.GetRequiredService<SnapshotEnvelopeCipher>();
		var packager = harness.Services.GetRequiredService<CanonicalSnapshotPackager>();
		var provider = harness.Services.GetRequiredService<GitHubBackupStoreProvider>();
		harness.Services.GetRequiredService<GitHubBackupCredentials>().Update(CreateConfig());

		var newer = await packager.CaptureFromHostAsync("windows-kvm", reason: "latest-backup");
		var older = await CanonicalSnapshotPackager.BuildFromItemsAsync(
			snapshotId: "20261212T200000Z-mac00001",
			createdUtc: newer.Manifest.CreatedUtc.AddHours(-2),
			originHostId: "mac-studio",
			hostSchemaVersion: LiveMcpDeckApplier.SupportedContractVersion,
			hostPlatform: "osx-arm64",
			rawItems: [("scripts/toggle-mic.json", Encoding.UTF8.GetBytes("""{"id":"toggle-mic","name":"Toggle Mic"}"""))]);

		var olderEnv = cipher.Seal(older, RecoveryKey);
		var newerEnv = cipher.Seal(newer, RecoveryKey);

		await provider.UploadSnapshotAsync(olderEnv, SnapshotEnvelopeCipher.SerializeEnvelope(olderEnv));
		await provider.UploadSnapshotAsync(newerEnv, SnapshotEnvelopeCipher.SerializeEnvelope(newerEnv));

		var coordinator = harness.Services.GetRequiredService<BackupRestoreCoordinator>();
		var listed = await coordinator.ListAvailableSnapshotsAsync();

		Assert.That(listed, Has.Count.EqualTo(2));
		Assert.Multiple(() =>
		{
			Assert.That(listed[0].SnapshotId, Is.EqualTo(newer.Manifest.SnapshotId));
			Assert.That(listed[0].OriginHostId, Is.EqualTo("windows-kvm"));
			Assert.That(listed[1].SnapshotId, Is.EqualTo(older.Manifest.SnapshotId));
			Assert.That(listed[1].OriginHostId, Is.EqualTo("mac-studio"));
			Assert.That(listed[0].CreatedUtc, Is.GreaterThan(listed[1].CreatedUtc));
		});
	}

	[Test]
	public async Task Restores_selected_snapshot_live_removes_stale_entities_and_records_okr3_telemetry()
	{
		using var fixture = new MacroDeckFixtureBuilder().WithStandardDeck();

		var mockGitHub = new FakePrivateGitHubServer();
		await using var harness = CreateHarness(fixture, mockGitHub);
		await harness.InitializeIntegrationsAsync();

		harness.Services.GetRequiredService<GitHubBackupCredentials>().Update(CreateConfig());

		var pushOutcome = await harness.Actions.ExecuteAsync(PushGitHubBackupAction.ActionId);
		Assert.That(pushOutcome.Succeeded, Is.True);

		var listed = await harness.Services.GetRequiredService<BackupRestoreCoordinator>().ListAvailableSnapshotsAsync();
		Assert.That(listed, Has.Count.EqualTo(1));
		var targetSnapshotId = listed[0].SnapshotId;

		// Mutate live host state and add a stale script that does not exist in the target snapshot.
		fixture.McpServer.UpsertScript("toggle-mic", "Toggle Mic", description: "MUTATED");
		fixture.McpServer.UpsertScript("stale-local-only", "Stale Script", description: "stale");

		var restoreOutcome = await harness.Actions.ExecuteAsync(
			RestoreGitHubBackupAction.ActionId,
			new Dictionary<string, object?> { [RestoreGitHubBackupAction.SnapshotIdParameter] = targetSnapshotId });

		Assert.That(restoreOutcome.Succeeded, Is.True);

		var scriptsAfter = fixture.McpServer.GetScripts();
		Assert.Multiple(() =>
		{
			Assert.That(scriptsAfter.Single(s => s["id"]?.GetValue<string>() == "toggle-mic")["description"]?.GetValue<string>(), Is.EqualTo("Mutes or unmutes microphone"));
			Assert.That(scriptsAfter.Any(s => s["id"]?.GetValue<string>() == "stale-local-only"), Is.False);
		});

		// INV-1: Pre-restore rollback snapshot was created under plugin data storage.
		var snapshotStore = harness.Services.GetRequiredService<PreChangeSnapshotStore>();
		Assert.That(snapshotStore.ListSnapshotDirectories(), Has.Count.GreaterThanOrEqualTo(1));

		// OKR-3 & CM-2: Verify restore telemetry and zero credential leakage.
		var auditFile = Path.Combine(fixture.PluginDataDirectory, "audit", "sync-audit.jsonl");
		var auditLines = await File.ReadAllLinesAsync(auditFile);
		Assert.That(auditLines, Is.Not.Empty);

		var restoreLine = auditLines.Last(static l => l.Contains("\"operation\":\"backup-restore\"", StringComparison.Ordinal));
		using var doc = JsonDocument.Parse(restoreLine);
		var root = doc.RootElement;
		Assert.Multiple(() =>
		{
			Assert.That(root.GetProperty("outcome").GetString(), Is.EqualTo("succeeded"));
			Assert.That(root.GetProperty("providerId").GetString(), Is.EqualTo("github"));
			Assert.That(root.GetProperty("snapshotId").GetString(), Is.EqualTo(targetSnapshotId));
			Assert.That(root.GetProperty("integrityVerified").GetBoolean(), Is.True);
			Assert.That(root.GetProperty("verifiedZeroExclusions").GetBoolean(), Is.True);
			Assert.That(root.GetProperty("reloadOutcome").GetString(), Is.EqualTo("live-reloaded"));
			Assert.That(root.GetProperty("restoredItemCount").GetInt32(), Is.EqualTo(4));
			Assert.That(restoreLine, Does.Not.Contain(SyntheticPat));
			Assert.That(restoreLine, Does.Not.Contain(RecoveryKey));
		});
	}

	[Test]
	public async Task Aborts_restore_before_modifying_live_host_on_wrong_recovery_key()
	{
		using var fixture = new MacroDeckFixtureBuilder().WithStandardDeck();

		var mockGitHub = new FakePrivateGitHubServer();
		await using var harness = CreateHarness(fixture, mockGitHub);
		await harness.InitializeIntegrationsAsync();

		harness.Services.GetRequiredService<GitHubBackupCredentials>().Update(CreateConfig());
		Assert.That((await harness.Actions.ExecuteAsync(PushGitHubBackupAction.ActionId)).Succeeded, Is.True);

		fixture.McpServer.UpsertScript("toggle-mic", "Toggle Mic", description: "LOCAL-MODIFIED");

		var outcome = await harness.Actions.ExecuteAsync(
			RestoreGitHubBackupAction.ActionId,
			new Dictionary<string, object?>
			{
				[RestoreGitHubBackupAction.RecoveryKeyParameter] = WrongRecoveryKey,
			});

		Assert.Multiple(() =>
		{
			Assert.That(outcome.Succeeded, Is.False);
			Assert.That(fixture.McpServer.GetScripts().Single(s => s["id"]?.GetValue<string>() == "toggle-mic")["description"]?.GetValue<string>(), Is.EqualTo("LOCAL-MODIFIED"));
			Assert.That(harness.Services.GetRequiredService<PreChangeSnapshotStore>().ListSnapshotDirectories(), Is.Empty);
		});
	}

	[Test]
	public async Task Rolls_back_cleanly_when_live_api_apply_fails_during_restore()
	{
		using var fixture = new MacroDeckFixtureBuilder().WithStandardDeck();

		var mockGitHub = new FakePrivateGitHubServer();
		await using var harness = CreateHarness(fixture, mockGitHub);
		await harness.InitializeIntegrationsAsync();

		harness.Services.GetRequiredService<GitHubBackupCredentials>().Update(CreateConfig());
		Assert.That((await harness.Actions.ExecuteAsync(PushGitHubBackupAction.ActionId)).Succeeded, Is.True);

		fixture.McpServer.UpsertScript("toggle-mic", "Toggle Mic", description: "PRE-RESTORE");
		fixture.McpServer.FailNextApplyChanges = true;

		var coordinator = harness.Services.GetRequiredService<BackupRestoreCoordinator>();
		var ex = Assert.ThrowsAsync<DeckApplyFailedException>(() => coordinator.RestoreSnapshotAsync());

		Assert.Multiple(() =>
		{
			Assert.That(ex!.RollbackSucceeded, Is.True);
			Assert.That(fixture.McpServer.GetScripts().Single(s => s["id"]?.GetValue<string>() == "toggle-mic")["description"]?.GetValue<string>(), Is.EqualTo("PRE-RESTORE"));
		});

		var auditFile = Path.Combine(fixture.PluginDataDirectory, "audit", "sync-audit.jsonl");
		var auditLines = await File.ReadAllLinesAsync(auditFile);
		var lastRestoreLine = auditLines.Last(static l => l.Contains("\"operation\":\"backup-restore\"", StringComparison.Ordinal));
		Assert.That(lastRestoreLine, Does.Contain("\"rollbackOutcome\":\"rolled-back\""));
	}

	[Test]
	public async Task Aborts_restore_when_api_contract_version_is_unrecognized_without_downloading_snapshot()
	{
		using var fixture = new MacroDeckFixtureBuilder().WithStandardDeck();
		fixture.McpServer.ContractVersion = "macrodeck-mcp/99";

		var mockGitHub = new FakePrivateGitHubServer();
		await using var harness = CreateHarness(fixture, mockGitHub);
		await harness.InitializeIntegrationsAsync();

		harness.Services.GetRequiredService<GitHubBackupCredentials>().Update(CreateConfig());

		var outcome = await harness.Actions.ExecuteAsync(RestoreGitHubBackupAction.ActionId);
		Assert.Multiple(() =>
		{
			Assert.That(outcome.Succeeded, Is.False);
			Assert.That(mockGitHub.RequestCount, Is.EqualTo(0));
		});
	}

	private static PluginTestHarness CreateHarness(
		MacroDeckFixtureBuilder fixture,
		FakePrivateGitHubServer server)
	{
		var harness = PluginTestHarness.Create(builder =>
		{
			builder
				.UseLocalization(Strings.LocalizationCatalog)
				.RegisterIntegration<PluginIntegration>();

			builder.Services.AddSingleton<TimeProvider>(new FixedTimeProvider(BaseUtc));
			builder.Services.AddDeckSyncVaultHostStorage(
				opts =>
				{
					opts.PluginDataDirectoryOverride = fixture.PluginDataDirectory;
				},
				gh =>
				{
					gh.ApiBaseUri = new Uri("https://api.github.test/");
					gh.InitialRetryDelay = TimeSpan.Zero;
					gh.MaxRetries = 1;
				});

			builder.Services.AddSingleton<IHttpClientFactory>(new RoutingHttpClientFactory(fixture.McpServer, server));
			builder.Services.AddSingleton(new SnapshotEnvelopeCipher(SnapshotEnvelopeCipher.MinAllowedKdfIterations));
		});

		FakeMacroDeckMcpServer.SeedLocalApiConfig(harness);
		return harness;
	}

	private static GitHubBackupConfigSnapshot CreateConfig() => new(
		EntryId: Guid.Parse("22222222-3333-4444-5555-666666666666"),
		Owner: "owner-user",
		Repository: "private-deck-vault",
		Branch: "main",
		PathPrefix: "snapshots",
		OriginHostId: "windows-kvm",
		PersonalAccessToken: SyntheticPat,
		OwnerRecoveryKey: RecoveryKey);

	private sealed class FakePrivateGitHubServer : HttpMessageHandler
	{
		private readonly Lock _lock = new();
		private readonly Dictionary<string, string> _filesBase64 = new(StringComparer.Ordinal);
		private int _requestCount;

		public int RequestCount
		{
			get
			{
				lock (_lock)
				{
					return _requestCount;
				}
			}
		}

		protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
		{
			lock (_lock)
			{
				_requestCount++;
			}

			var path = request.RequestUri!.AbsolutePath;
			if (request.Method == HttpMethod.Get && path.EndsWith("/repos/owner-user/private-deck-vault", StringComparison.Ordinal))
			{
				return Json(HttpStatusCode.OK, """{"private":true,"default_branch":"main","permissions":{"push":true,"pull":true}}""");
			}

			if (request.Method == HttpMethod.Put && path.Contains("/contents/", StringComparison.Ordinal))
			{
				var marker = "/contents/";
				var repoPath = Uri.UnescapeDataString(path[(path.IndexOf(marker, StringComparison.Ordinal) + marker.Length)..]);
				var body = await request.Content!.ReadAsStringAsync(cancellationToken);
				using var doc = JsonDocument.Parse(body);
				var contentBase64 = doc.RootElement.GetProperty("content").GetString()!;

				lock (_lock)
				{
					_filesBase64[repoPath] = contentBase64;
				}

				return Json(HttpStatusCode.Created, """{"commit":{"sha":"commit-sha-123"}}""");
			}

			if (request.Method == HttpMethod.Get && path.Contains("/git/trees/", StringComparison.Ordinal))
			{
				object[] entries;
				lock (_lock)
				{
					entries = _filesBase64.Keys
						.Select(static k => (object)new { path = k, type = "blob" })
						.ToArray();
				}

				return Json(HttpStatusCode.OK, JsonSerializer.Serialize(new { tree = entries }));
			}

			if (request.Method == HttpMethod.Get && path.Contains("/contents/", StringComparison.Ordinal))
			{
				var marker = "/contents/";
				var repoPath = Uri.UnescapeDataString(path[(path.IndexOf(marker, StringComparison.Ordinal) + marker.Length)..]);
				string? contentBase64;
				lock (_lock)
				{
					_filesBase64.TryGetValue(repoPath, out contentBase64);
				}

				if (contentBase64 is null)
				{
					return Json(HttpStatusCode.NotFound, """{"message":"Not Found"}""");
				}

				return Json(HttpStatusCode.OK, JsonSerializer.Serialize(new { content = contentBase64, encoding = "base64" }));
			}

			return Json(HttpStatusCode.NotFound, """{"message":"Not Found"}""");
		}

		private static HttpResponseMessage Json(HttpStatusCode code, string json) =>
			new(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
	}

	private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
	{
		public override DateTimeOffset GetUtcNow() => utcNow;
	}
}
