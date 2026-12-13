using System.Net;
using System.Text;
using System.Text.Json;
using DeckSyncVault.Plugin.Backups;
using DeckSyncVault.Plugin.HostStorage;
using DeckSyncVault.Plugin.Integration;
using DeckSyncVault.Plugin.Snapshots;
using MacroDeck.Plugin.Protocol.Capabilities.Issues;
using MacroDeck.Plugin.Testing;
using MacroDeck.Sdk.Notifications;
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
		using var fixture = new MacroDeckFixtureBuilder()
			.WithStandardLayout(includeSecretsAndExcluded: true)
			.WithSupported312Migrations();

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
			hostSchemaVersion: "20261127204435_AddDeviceStarterProfilePending",
			hostPlatform: "osx-arm64",
			rawItems: [("scripts/toggle-mic.json", Encoding.UTF8.GetBytes("""{"id":"mac-v1"}"""))]);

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
	public async Task Restores_selected_snapshot_removes_stale_files_preserves_local_identity_and_records_okr3_telemetry()
	{
		using var fixture = new MacroDeckFixtureBuilder()
			.WithStandardLayout(includeSecretsAndExcluded: true)
			.WithSupported312Migrations();

		var originalSyncable = CaptureSyncableBytes(fixture.DataDirectory);
		var excludedBefore = CaptureExcludedBytes(fixture);

		var mockGitHub = new FakePrivateGitHubServer();
		await using var harness = CreateHarness(fixture, mockGitHub);
		await harness.InitializeIntegrationsAsync();

		harness.Services.GetRequiredService<GitHubBackupCredentials>().Update(CreateConfig());

		// Push the clean baseline snapshot to the private GitHub mock.
		var pushOutcome = await harness.Actions.ExecuteAsync(PushGitHubBackupAction.ActionId);
		Assert.That(pushOutcome.Succeeded, Is.True);

		var listed = await harness.Services.GetRequiredService<BackupRestoreCoordinator>().ListAvailableSnapshotsAsync();
		Assert.That(listed, Has.Count.EqualTo(1));
		var targetSnapshotId = listed[0].SnapshotId;

		// Mutate the host profile and add a stale file that does not exist in the target snapshot.
		fixture.WriteFileUnderData("scripts/toggle-mic.json", """{"id":"toggle-mic","mutated":true}""");
		fixture.WriteFileUnderData("scripts/stale-local-only.json", """{"stale":true}""");

		// Execute verified atomic restore via the plugin action.
		var restoreOutcome = await harness.Actions.ExecuteAsync(
			RestoreGitHubBackupAction.ActionId,
			new Dictionary<string, object?> { [RestoreGitHubBackupAction.SnapshotIdParameter] = targetSnapshotId });

		Assert.That(restoreOutcome.Succeeded, Is.True);

		// Verify 100% of original syncable items are restored byte-for-byte and stale file is gone.
		AssertSyncableBytesEqual(fixture.DataDirectory, originalSyncable);
		Assert.That(File.Exists(Path.Combine(fixture.DataDirectory, "scripts", "stale-local-only.json")), Is.False);

		// INV-4: Machine-local identity and secrets remain untouched.
		AssertExcludedBytesUnchanged(fixture, excludedBefore);

		// INV-1: Pre-restore rollback snapshot was created under plugin data storage.
		var snapshotStore = harness.Services.GetRequiredService<PreChangeSnapshotStore>();
		Assert.That(snapshotStore.ListSnapshotDirectories(), Has.Count.GreaterThanOrEqualTo(1));

		// AD-3: Restart confirmation issue + dialog notification surfaced without killing host.
		var issues = (await harness.Issues.GetIssuesAsync()).DataAs<IssueListResult>()!;
		Assert.That(issues.Issues.Any(static i => i.Id == PluginIntegration.HostRestartRequiredIssueId), Is.True);
		Assert.That(harness.Context.NotificationService.Shown.Any(static n => n.Options.Popup == NotificationPopup.Dialog), Is.True);

		// OKR-3 & CM-2: Verify restore_start_utc / restore_verified_utc telemetry and zero credential leakage.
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
			Assert.That(root.GetProperty("restoredItemCount").GetInt32(), Is.EqualTo(originalSyncable.Count));
			Assert.That(root.GetProperty("restoreStartUtc").GetString(), Is.Not.Null.And.Not.Empty);
			Assert.That(root.GetProperty("restoreVerifiedUtc").GetString(), Is.Not.Null.And.Not.Empty);
			Assert.That(root.GetProperty("durationMs").GetDouble(), Is.LessThan(120_000));
			Assert.That(restoreLine, Does.Not.Contain(SyntheticPat));
			Assert.That(restoreLine, Does.Not.Contain(RecoveryKey));
		});

		var allMessages = string.Join('\n', harness.Logs.Events.Select(static e => e.Message));
		Assert.Multiple(() =>
		{
			Assert.That(harness.Logs.WithProperty("Operation", "backup-restore"), Has.Count.GreaterThanOrEqualTo(1));
			Assert.That(allMessages, Does.Contain("restore_start_utc="));
			Assert.That(allMessages, Does.Contain("restore_verified_utc="));
			Assert.That(allMessages, Does.Not.Contain(SyntheticPat));
			Assert.That(allMessages, Does.Not.Contain(RecoveryKey));
		});
	}

	[Test]
	public async Task Aborts_restore_before_touching_host_files_on_wrong_recovery_key()
	{
		using var fixture = new MacroDeckFixtureBuilder()
			.WithStandardLayout(includeSecretsAndExcluded: true)
			.WithSupported312Migrations();

		var mockGitHub = new FakePrivateGitHubServer();
		await using var harness = CreateHarness(fixture, mockGitHub);
		await harness.InitializeIntegrationsAsync();

		harness.Services.GetRequiredService<GitHubBackupCredentials>().Update(CreateConfig());
		Assert.That((await harness.Actions.ExecuteAsync(PushGitHubBackupAction.ActionId)).Succeeded, Is.True);

		fixture.WriteFileUnderData("scripts/toggle-mic.json", """{"id":"local-modified"}""");
		var syncableBeforeRestore = CaptureSyncableBytes(fixture.DataDirectory);

		var outcome = await harness.Actions.ExecuteAsync(
			RestoreGitHubBackupAction.ActionId,
			new Dictionary<string, object?>
			{
				[RestoreGitHubBackupAction.RecoveryKeyParameter] = WrongRecoveryKey,
			});

		Assert.That(outcome.Succeeded, Is.False);
		AssertSyncableBytesEqual(fixture.DataDirectory, syncableBeforeRestore);

		// No pre-restore snapshot should be created because decryption aborted before touching disk.
		var snapshotStore = harness.Services.GetRequiredService<PreChangeSnapshotStore>();
		Assert.That(snapshotStore.ListSnapshotDirectories(), Is.Empty);
	}

	[Test]
	public async Task Rolls_back_cleanly_including_deleted_stale_files_when_restore_is_interrupted_mid_commit()
	{
		using var fixture = new MacroDeckFixtureBuilder()
			.WithStandardLayout(includeSecretsAndExcluded: true)
			.WithSupported312Migrations();

		var mockGitHub = new FakePrivateGitHubServer();
		await using var harness = CreateHarness(fixture, mockGitHub);
		await harness.InitializeIntegrationsAsync();

		harness.Services.GetRequiredService<GitHubBackupCredentials>().Update(CreateConfig());
		Assert.That((await harness.Actions.ExecuteAsync(PushGitHubBackupAction.ActionId)).Succeeded, Is.True);

		// Add a stale file and mutate an existing file before attempting restore with a mid-commit fault.
		fixture.WriteFileUnderData("scripts/stale-must-survive-rollback.json", """{"keep":true}""");
		fixture.WriteFileUnderData("scripts/toggle-mic.json", """{"id":"pre-restore-version"}""");

		var preRestoreSyncable = CaptureSyncableBytes(fixture.DataDirectory);
		var excludedBefore = CaptureExcludedBytes(fixture);

		var coordinator = harness.Services.GetRequiredService<BackupRestoreCoordinator>();
		var ex = Assert.ThrowsAsync<DeckApplyFailedException>(() =>
			coordinator.RestoreSnapshotInternalAsync(
				snapshotId: null,
				recoveryKeyOverride: null,
				faultHook: point =>
				{
					if (point == ApplyFaultInjectionPoint.MidCommitAfterFirstFile)
					{
						throw new IOException("Simulated power loss during restore commit");
					}
				},
				CancellationToken.None));

		Assert.That(ex!.RollbackSucceeded, Is.True);

		// Every pre-restore syncable file (including the stale file) must be restored byte-for-byte identically.
		AssertSyncableBytesEqual(fixture.DataDirectory, preRestoreSyncable);
		AssertExcludedBytesUnchanged(fixture, excludedBefore);

		var auditFile = Path.Combine(fixture.PluginDataDirectory, "audit", "sync-audit.jsonl");
		var auditLines = await File.ReadAllLinesAsync(auditFile);
		Assert.That(auditLines, Is.Not.Empty);
		var lastRestoreLine = auditLines.Last(static l => l.Contains("\"operation\":\"backup-restore\"", StringComparison.Ordinal));
		Assert.That(lastRestoreLine, Does.Contain("\"rollbackOutcome\":\"rolled-back\""));
	}

	[Test]
	public async Task Aborts_restore_when_host_schema_is_unrecognized_without_downloading_snapshot()
	{
		using var fixture = new MacroDeckFixtureBuilder()
			.WithStandardLayout(includeSecretsAndExcluded: true)
			.WithDatabaseMigrations("20261017111127_Initial", "20270808000000_UnknownSchema");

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
		FakePrivateGitHubServer server) =>
		PluginTestHarness.Create(builder =>
		{
			builder
				.UseLocalization(Strings.LocalizationCatalog)
				.RegisterIntegration<PluginIntegration>();

			builder.Services.AddSingleton<TimeProvider>(new FixedTimeProvider(BaseUtc));
			builder.Services.AddDeckSyncVaultHostStorage(
				opts =>
				{
					opts.HostDataDirectoryOverride = fixture.HostRootDirectory;
					opts.PluginDataDirectoryOverride = fixture.PluginDataDirectory;
				},
				gh =>
				{
					gh.ApiBaseUri = new Uri("https://api.github.test/");
					gh.InitialRetryDelay = TimeSpan.Zero;
					gh.MaxRetries = 1;
				});

			builder.Services.AddSingleton<IHttpClientFactory>(new SingleHandlerHttpClientFactory(server));
			builder.Services.AddSingleton(new SnapshotEnvelopeCipher(SnapshotEnvelopeCipher.MinAllowedKdfIterations));
		});

	private static GitHubBackupConfigSnapshot CreateConfig() => new(
		EntryId: Guid.Parse("22222222-3333-4444-5555-666666666666"),
		Owner: "owner-user",
		Repository: "private-deck-vault",
		Branch: "main",
		PathPrefix: "snapshots",
		OriginHostId: "windows-kvm",
		PersonalAccessToken: SyntheticPat,
		OwnerRecoveryKey: RecoveryKey);

	private static Dictionary<string, byte[]> CaptureSyncableBytes(string dataDirectory)
	{
		var map = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
		foreach (var entry in HostExclusionPolicy.EnumerateSyncableFiles(dataDirectory))
		{
			map[entry.RelativePathUnderData] = File.ReadAllBytes(entry.FullPath);
		}

		return map;
	}

	private static void AssertSyncableBytesEqual(string dataDirectory, Dictionary<string, byte[]> expected)
	{
		Assert.That(expected, Is.Not.Empty);
		var actual = CaptureSyncableBytes(dataDirectory);
		Assert.That(actual.Keys.OrderBy(static k => k, StringComparer.Ordinal),
			Is.EqualTo(expected.Keys.OrderBy(static k => k, StringComparer.Ordinal)));

		foreach (var (rel, expectedBytes) in expected)
		{
			Assert.That(actual[rel], Is.EqualTo(expectedBytes), $"Syncable file mismatch at '{rel}'.");
		}
	}

	private static Dictionary<string, byte[]> CaptureExcludedBytes(MacroDeckFixtureBuilder fixture)
	{
		string[] paths =
		[
			"keys/host-identity.pem",
			"companion-app/pairings.json",
			"database.db",
			"data/profiles/secret-approvals/backfilled/approval.json",
		];

		var map = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
		foreach (var rel in paths)
		{
			map[rel] = File.ReadAllBytes(Path.Combine(fixture.HostRootDirectory, rel.Replace('/', Path.DirectorySeparatorChar)));
		}

		return map;
	}

	private static void AssertExcludedBytesUnchanged(MacroDeckFixtureBuilder fixture, Dictionary<string, byte[]> expected)
	{
		Assert.That(expected, Is.Not.Empty);
		foreach (var (rel, bytes) in expected)
		{
			var full = Path.Combine(fixture.HostRootDirectory, rel.Replace('/', Path.DirectorySeparatorChar));
			Assert.That(File.Exists(full), Is.True);
			Assert.That(File.ReadAllBytes(full), Is.EqualTo(bytes), $"Excluded host file '{rel}' was modified.");
		}
	}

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

	private sealed class SingleHandlerHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
	{
		public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
	}

	private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
	{
		public override DateTimeOffset GetUtcNow() => utcNow;
	}
}
