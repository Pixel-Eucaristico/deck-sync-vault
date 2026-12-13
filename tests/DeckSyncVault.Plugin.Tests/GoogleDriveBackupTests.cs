using System.Net;
using System.Text;
using System.Text.Json;
using System.Web;
using DeckSyncVault.Plugin.Backups;
using DeckSyncVault.Plugin.HostStorage;
using DeckSyncVault.Plugin.Integration;
using DeckSyncVault.Plugin.LanSync;
using DeckSyncVault.Plugin.Snapshots;
using MacroDeck.Plugin.Protocol.Capabilities.Issues;
using MacroDeck.Plugin.Testing;
using MacroDeck.Sdk.ConfigFlow;
using MacroDeck.Sdk.Http;
using MacroDeck.Sdk.Notifications;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;

namespace DeckSyncVault.Plugin.Tests;

[TestFixture]
public sealed class GoogleDriveBackupTests
{
	private const string ClientId = "1234567890-testclient.apps.googleusercontent.com";
	private const string RecoveryKey = "owner-drive-vault-recovery-key-2026";
	private const string WrongRecoveryKey = "wrong-drive-vault-recovery-key-2026";
	private static readonly string SyntheticClientSecret = string.Concat("GOCSPX-", new string('S', 24));
	private static readonly string InitialAccessToken = string.Concat("ya29.initial_", new string('A', 32));
	private static readonly string RefreshedAccessToken = string.Concat("ya29.refreshed_", new string('B', 32));
	private static readonly string SyntheticRefreshToken = string.Concat("1//0refresh_", new string('R', 32));

	[Test]
	public async Task OAuth_pkce_config_flow_sends_s256_challenge_exchanges_code_verifier_and_stores_tokens_as_secrets()
	{
		using var fixture = new MacroDeckFixtureBuilder()
			.WithStandardLayout(includeSecretsAndExcluded: true)
			.WithSupported312Migrations();

		var mockDrive = new FakeGoogleDriveServer();
		await using var harness = CreateHarness(fixture, mockDrive);
		await harness.InitializeIntegrationsAsync();

		var flow = new DeckSyncVaultConfigFlow(
			harness.Services.GetRequiredService<GitHubBackupStoreProvider>(),
			harness.Services.GetRequiredService<GitHubBackupCredentials>(),
			harness.Services.GetRequiredService<GoogleDriveBackupStoreProvider>(),
			harness.Services.GetRequiredService<GoogleDriveBackupCredentials>(),
			harness.Services.GetRequiredService<PeerIdentityStore>(),
			harness.Services.GetRequiredService<LanPeerCredentials>());

		var oauthContext = new FakeOAuthConfigFlowContext();

		// Step 0: Select Google Drive target.
		var start = await flow.StartAsync(oauthContext, CancellationToken.None);
		Assert.That(start.Kind, Is.EqualTo(ConfigFlowResultKind.Step));
		Assert.That(start.NextStep!.StepId, Is.EqualTo(DeckSyncVaultConfigFlow.SelectTargetStepId));

		var setupStep = await flow.SubmitAsync(
			DeckSyncVaultConfigFlow.SelectTargetStepId,
			new Dictionary<string, object?> { [DeckSyncVaultConfigFlow.TargetTypeField] = GoogleDriveBackupStoreProvider.GoogleDriveProviderId },
			oauthContext,
			CancellationToken.None);

		Assert.That(setupStep.Kind, Is.EqualTo(ConfigFlowResultKind.Step));
		Assert.That(setupStep.NextStep!.StepId, Is.EqualTo(GoogleDriveBackupConfigFlow.SetupStepId));

		// Step 1: Submit owner OAuth Client ID + recovery key -> expect External PKCE redirect URL.
		var externalResult = await flow.SubmitAsync(
			GoogleDriveBackupConfigFlow.SetupStepId,
			new Dictionary<string, object?>
			{
				[GoogleDriveBackupConfigFlow.ClientIdField] = ClientId,
				[GoogleDriveBackupConfigFlow.ClientSecretField] = SyntheticClientSecret,
				[GoogleDriveBackupConfigFlow.OwnerRecoveryKeyField] = RecoveryKey,
				[GoogleDriveBackupConfigFlow.FolderNameField] = "My Deck Vault",
				[GoogleDriveBackupConfigFlow.OriginHostIdField] = "windows-kvm",
			},
			oauthContext,
			CancellationToken.None);

		Assert.That(externalResult.Kind, Is.EqualTo(ConfigFlowResultKind.External));
		var authUri = new Uri(externalResult.ExternalUrl!);
		var query = HttpUtility.ParseQueryString(authUri.Query);
		var challenge = query["code_challenge"];

		Assert.Multiple(() =>
		{
			Assert.That(query["client_id"], Is.EqualTo(ClientId));
			Assert.That(query["scope"], Is.EqualTo(GoogleDriveBackupOptions.DriveFileScope));
			Assert.That(query["code_challenge_method"], Is.EqualTo("S256"));
			Assert.That(query["state"], Is.EqualTo(oauthContext.OAuth.State));
			Assert.That(query["redirect_uri"], Is.EqualTo(oauthContext.OAuth.RedirectUri));
			Assert.That(challenge, Is.Not.Null.And.Not.Empty);
		});

		// Step 2: Host delivers OAuth authorization code -> exchange sends matching PKCE code_verifier.
		oauthContext.SetAuthorizationCode("synthetic-oauth-auth-code-123");
		var completeResult = await flow.SubmitAsync(
			GoogleDriveBackupConfigFlow.AuthorizeStepId,
			new Dictionary<string, object?>(),
			oauthContext,
			CancellationToken.None);

		Assert.That(completeResult.Kind, Is.EqualTo(ConfigFlowResultKind.Complete));
		Assert.That(mockDrive.LastCodeVerifier, Is.Not.Null.And.Not.Empty);
		Assert.That(GoogleDriveBackupCredentials.ComputePkceS256Challenge(mockDrive.LastCodeVerifier!), Is.EqualTo(challenge));

		var values = completeResult.Values!;
		Assert.Multiple(() =>
		{
			Assert.That(values[GoogleDriveBackupConfigFlow.TargetTypeField].Value, Is.EqualTo(GoogleDriveBackupStoreProvider.GoogleDriveProviderId));
			Assert.That(values[GoogleDriveBackupConfigFlow.AccessTokenField].IsSecret, Is.True);
			Assert.That(values[GoogleDriveBackupConfigFlow.RefreshTokenField].IsSecret, Is.True);
			Assert.That(values[GoogleDriveBackupConfigFlow.ClientSecretField].IsSecret, Is.True);
			Assert.That(values[GoogleDriveBackupConfigFlow.OwnerRecoveryKeyField].IsSecret, Is.True);
			Assert.That(values.ContainsKey("codeVerifier"), Is.False);
		});
	}

	[Test]
	public async Task Push_google_drive_backup_refreshes_expired_token_uploads_encrypted_snapshot_and_records_zero_leak_audit()
	{
		using var fixture = new MacroDeckFixtureBuilder()
			.WithStandardLayout(includeSecretsAndExcluded: true)
			.WithSupported312Migrations();

		var mockDrive = new FakeGoogleDriveServer();
		await using var harness = CreateHarness(fixture, mockDrive);
		await harness.InitializeIntegrationsAsync();

		var persistedRotatedToken = false;
		var creds = harness.Services.GetRequiredService<GoogleDriveBackupCredentials>();
		creds.AttachTokenPersistence((_, accessToken, _, _, _) =>
		{
			persistedRotatedToken = string.Equals(accessToken, RefreshedAccessToken, StringComparison.Ordinal);
			return Task.CompletedTask;
		});

		// Seed an expired access token to prove automatic OAuth refresh before Drive upload.
		creds.Update(CreateDriveConfig(accessToken: InitialAccessToken, expiresAtUtc: DateTimeOffset.MinValue));

		var pushOutcome = await harness.Actions.ExecuteAsync(
			PushGoogleDriveBackupAction.ActionId,
			new Dictionary<string, object?> { ["reason"] = "E03 Drive backup" });

		Assert.Multiple(() =>
		{
			Assert.That(pushOutcome.Succeeded, Is.True);
			Assert.That(mockDrive.RefreshCount, Is.EqualTo(1));
			Assert.That(persistedRotatedToken, Is.True);
			Assert.That(mockDrive.UploadedFiles, Has.Count.EqualTo(1));
		});

		var uploadedRaw = Encoding.UTF8.GetString(mockDrive.UploadedFiles.Values.Single().Bytes);
		Assert.Multiple(() =>
		{
			Assert.That(uploadedRaw, Does.Not.Contain("morning-routine"));
			Assert.That(uploadedRaw, Does.Not.Contain("host-identity.pem"));
			Assert.That(uploadedRaw, Does.Not.Contain(InitialAccessToken));
			Assert.That(uploadedRaw, Does.Not.Contain(RefreshedAccessToken));
			Assert.That(uploadedRaw, Does.Not.Contain(SyntheticRefreshToken));
			Assert.That(uploadedRaw, Does.Not.Contain(SyntheticClientSecret));
			Assert.That(uploadedRaw, Does.Not.Contain(RecoveryKey));
		});

		var auditFile = Path.Combine(fixture.PluginDataDirectory, "audit", "sync-audit.jsonl");
		var auditLines = await File.ReadAllLinesAsync(auditFile);
		Assert.That(auditLines, Is.Not.Empty);

		var pushLine = auditLines.Last(static l => l.Contains("\"operation\":\"backup-push\"", StringComparison.Ordinal));
		Assert.Multiple(() =>
		{
			Assert.That(pushLine, Does.Contain("\"providerId\":\"google-drive\""));
			Assert.That(pushLine, Does.Contain("\"outcome\":\"succeeded\""));
			Assert.That(pushLine, Does.Contain("\"verifiedZeroExclusions\":true"));
			Assert.That(pushLine, Does.Not.Contain(RefreshedAccessToken));
			Assert.That(pushLine, Does.Not.Contain(SyntheticRefreshToken));
			Assert.That(pushLine, Does.Not.Contain(RecoveryKey));
		});
	}

	[Test]
	public async Task Surfaces_reauth_required_when_refresh_token_is_revoked_without_leaking_secrets()
	{
		using var fixture = new MacroDeckFixtureBuilder()
			.WithStandardLayout(includeSecretsAndExcluded: false)
			.WithSupported312Migrations();

		var mockDrive = new FakeGoogleDriveServer { RejectRefreshWithInvalidGrant = true };
		await using var harness = CreateHarness(fixture, mockDrive);
		await harness.InitializeIntegrationsAsync();

		harness.Services.GetRequiredService<GoogleDriveBackupCredentials>()
			.Update(CreateDriveConfig(accessToken: InitialAccessToken, expiresAtUtc: DateTimeOffset.MinValue));

		var outcome = await harness.Actions.ExecuteAsync(PushGoogleDriveBackupAction.ActionId);
		Assert.That(outcome.Succeeded, Is.False);

		var logs = string.Join('\n', harness.Logs.Events.Select(static e => e.Message));
		Assert.Multiple(() =>
		{
			Assert.That(logs, Does.Not.Contain(InitialAccessToken));
			Assert.That(logs, Does.Not.Contain(SyntheticRefreshToken));
			Assert.That(logs, Does.Not.Contain(SyntheticClientSecret));
			Assert.That(logs, Does.Not.Contain(RecoveryKey));
		});
	}

	[Test]
	public async Task Restores_google_drive_snapshot_after_token_refresh_removes_stale_files_and_records_okr3_telemetry()
	{
		using var fixture = new MacroDeckFixtureBuilder()
			.WithStandardLayout(includeSecretsAndExcluded: true)
			.WithSupported312Migrations();

		var originalSyncable = CaptureSyncableBytes(fixture.DataDirectory);
		var excludedBefore = CaptureExcludedBytes(fixture);

		var mockDrive = new FakeGoogleDriveServer();
		await using var harness = CreateHarness(fixture, mockDrive);
		await harness.InitializeIntegrationsAsync();

		var creds = harness.Services.GetRequiredService<GoogleDriveBackupCredentials>();
		creds.Update(CreateDriveConfig(accessToken: RefreshedAccessToken, expiresAtUtc: DateTimeOffset.UtcNow.AddHours(1)));

		Assert.That((await harness.Actions.ExecuteAsync(PushGoogleDriveBackupAction.ActionId)).Succeeded, Is.True);

		var driveProvider = harness.Services.GetRequiredService<GoogleDriveBackupStoreProvider>();
		var listed = await driveProvider.ListSnapshotsAsync();
		Assert.That(listed, Has.Count.EqualTo(1));
		var targetSnapshotId = listed[0].SnapshotId;

		// Mutate host state, add a stale file, and expire the access token right before restore (Story 3.2 high-risk check).
		fixture.WriteFileUnderData("scripts/toggle-mic.json", """{"id":"mutated-before-drive-restore"}""");
		fixture.WriteFileUnderData("scripts/stale-drive-file.json", """{"stale":true}""");
		creds.Update(CreateDriveConfig(accessToken: InitialAccessToken, expiresAtUtc: DateTimeOffset.MinValue));

		var restoreOutcome = await harness.Actions.ExecuteAsync(
			RestoreGoogleDriveBackupAction.ActionId,
			new Dictionary<string, object?> { [RestoreGoogleDriveBackupAction.SnapshotIdParameter] = targetSnapshotId });

		Assert.Multiple(() =>
		{
			Assert.That(restoreOutcome.Succeeded, Is.True);
			Assert.That(mockDrive.RefreshCount, Is.EqualTo(1));
		});

		AssertSyncableBytesEqual(fixture.DataDirectory, originalSyncable);
		Assert.That(File.Exists(Path.Combine(fixture.DataDirectory, "scripts", "stale-drive-file.json")), Is.False);
		AssertExcludedBytesUnchanged(fixture, excludedBefore);

		// AD-3 restart confirmation + OKR-3 restore telemetry.
		var issues = (await harness.Issues.GetIssuesAsync()).DataAs<IssueListResult>()!;
		Assert.That(issues.Issues.Any(static i => i.Id == PluginIntegration.HostRestartRequiredIssueId), Is.True);
		Assert.That(harness.Context.NotificationService.Shown.Any(static n => n.Options.Popup == NotificationPopup.Dialog), Is.True);

		var auditFile = Path.Combine(fixture.PluginDataDirectory, "audit", "sync-audit.jsonl");
		var auditLines = await File.ReadAllLinesAsync(auditFile);
		Assert.That(auditLines, Is.Not.Empty);

		var restoreLine = auditLines.Last(static l => l.Contains("\"operation\":\"backup-restore\"", StringComparison.Ordinal));
		using var doc = JsonDocument.Parse(restoreLine);
		var root = doc.RootElement;
		Assert.Multiple(() =>
		{
			Assert.That(root.GetProperty("providerId").GetString(), Is.EqualTo("google-drive"));
			Assert.That(root.GetProperty("outcome").GetString(), Is.EqualTo("succeeded"));
			Assert.That(root.GetProperty("integrityVerified").GetBoolean(), Is.True);
			Assert.That(root.GetProperty("restoredItemCount").GetInt32(), Is.EqualTo(originalSyncable.Count));
			Assert.That(root.GetProperty("restoreStartUtc").GetString(), Is.Not.Null.And.Not.Empty);
			Assert.That(root.GetProperty("restoreVerifiedUtc").GetString(), Is.Not.Null.And.Not.Empty);
			Assert.That(root.GetProperty("durationMs").GetDouble(), Is.LessThan(120_000));
			Assert.That(restoreLine, Does.Not.Contain(RefreshedAccessToken));
			Assert.That(restoreLine, Does.Not.Contain(SyntheticRefreshToken));
			Assert.That(restoreLine, Does.Not.Contain(RecoveryKey));
		});
	}

	[Test]
	public async Task Rolls_back_cleanly_on_interrupted_google_drive_restore_and_rejects_wrong_recovery_key()
	{
		using var fixture = new MacroDeckFixtureBuilder()
			.WithStandardLayout(includeSecretsAndExcluded: true)
			.WithSupported312Migrations();

		var mockDrive = new FakeGoogleDriveServer();
		await using var harness = CreateHarness(fixture, mockDrive);
		await harness.InitializeIntegrationsAsync();

		harness.Services.GetRequiredService<GoogleDriveBackupCredentials>()
			.Update(CreateDriveConfig(accessToken: RefreshedAccessToken, expiresAtUtc: DateTimeOffset.UtcNow.AddHours(1)));

		Assert.That((await harness.Actions.ExecuteAsync(PushGoogleDriveBackupAction.ActionId)).Succeeded, Is.True);

		fixture.WriteFileUnderData("scripts/stale-survives-drive-rollback.json", """{"keep":true}""");
		fixture.WriteFileUnderData("scripts/toggle-mic.json", """{"id":"pre-restore"}""");

		var preRestoreSyncable = CaptureSyncableBytes(fixture.DataDirectory);
		var excludedBefore = CaptureExcludedBytes(fixture);

		// Wrong recovery key aborts before modifying host files.
		var wrongKeyOutcome = await harness.Actions.ExecuteAsync(
			RestoreGoogleDriveBackupAction.ActionId,
			new Dictionary<string, object?> { [RestoreGoogleDriveBackupAction.RecoveryKeyParameter] = WrongRecoveryKey });
		Assert.That(wrongKeyOutcome.Succeeded, Is.False);
		AssertSyncableBytesEqual(fixture.DataDirectory, preRestoreSyncable);

		// Mid-commit interruption triggers automatic rollback restoring all pre-restore files including stale ones.
		var restoreCoordinator = harness.Services.GetRequiredService<BackupRestoreCoordinator>();
		var driveProvider = harness.Services.GetRequiredService<GoogleDriveBackupStoreProvider>();
		var ex = Assert.ThrowsAsync<DeckApplyFailedException>(() =>
			restoreCoordinator.RestoreFromProviderInternalAsync(
				driveProvider,
				RecoveryKey,
				snapshotId: null,
				recoveryKeyOverride: null,
				faultHook: p =>
				{
					if (p == ApplyFaultInjectionPoint.MidCommitAfterFirstFile)
					{
						throw new IOException("Simulated interruption during Drive restore");
					}
				},
				CancellationToken.None));

		Assert.That(ex!.RollbackSucceeded, Is.True);
		AssertSyncableBytesEqual(fixture.DataDirectory, preRestoreSyncable);
		AssertExcludedBytesUnchanged(fixture, excludedBefore);
	}

	private static PluginTestHarness CreateHarness(MacroDeckFixtureBuilder fixture, FakeGoogleDriveServer server) =>
		PluginTestHarness.Create(builder =>
		{
			builder
				.UseLocalization(Strings.LocalizationCatalog)
				.RegisterIntegration<PluginIntegration>();

			builder.Services.AddDeckSyncVaultHostStorage(
				opts =>
				{
					opts.HostDataDirectoryOverride = fixture.HostRootDirectory;
					opts.PluginDataDirectoryOverride = fixture.PluginDataDirectory;
				},
				configureGoogleDrive: gd =>
				{
					gd.AuthorizeEndpoint = new Uri("https://accounts.google.test/o/oauth2/v2/auth");
					gd.TokenEndpoint = new Uri("https://oauth2.google.test/token");
					gd.DriveApiBaseUri = new Uri("https://drive.google.test/drive/v3/");
					gd.DriveUploadBaseUri = new Uri("https://drive.google.test/upload/drive/v3/");
					gd.InitialRetryDelay = TimeSpan.Zero;
					gd.MaxRetries = 1;
				});

			builder.Services.AddSingleton<IHttpClientFactory>(new SingleHandlerHttpClientFactory(server));
			builder.Services.AddSingleton(new SnapshotEnvelopeCipher(SnapshotEnvelopeCipher.MinAllowedKdfIterations));
		});

	private static GoogleDriveBackupConfigSnapshot CreateDriveConfig(string accessToken, DateTimeOffset expiresAtUtc) => new(
		EntryId: Guid.Parse("33333333-4444-5555-6666-777777777777"),
		ClientId: ClientId,
		ClientSecret: SyntheticClientSecret,
		AccessToken: accessToken,
		RefreshToken: SyntheticRefreshToken,
		AccessTokenExpiresAtUtc: expiresAtUtc,
		FolderName: "Deck Sync Vault Backups",
		OriginHostId: "windows-kvm",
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

		foreach (var (rel, bytes) in expected)
		{
			Assert.That(actual[rel], Is.EqualTo(bytes), $"Syncable mismatch at '{rel}'.");
		}
	}

	private static Dictionary<string, byte[]> CaptureExcludedBytes(MacroDeckFixtureBuilder fixture)
	{
		string[] paths = ["keys/host-identity.pem", "companion-app/pairings.json", "database.db"];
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
			Assert.That(File.ReadAllBytes(full), Is.EqualTo(bytes), $"Excluded file '{rel}' was modified.");
		}
	}

	private sealed class FakeGoogleDriveServer : HttpMessageHandler
	{
		private readonly Lock _lock = new();
		private string? _folderId;
		private int _fileSeq;

		public bool RejectRefreshWithInvalidGrant { get; set; }

		public string? LastCodeVerifier { get; private set; }

		public int RefreshCount { get; private set; }

		public Dictionary<string, StoredDriveFile> UploadedFiles { get; } = new(StringComparer.Ordinal);

		protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
		{
			var uri = request.RequestUri!;

			// Token endpoint (code exchange or refresh)
			if (uri.Host.Equals("oauth2.google.test", StringComparison.OrdinalIgnoreCase))
			{
				var body = await request.Content!.ReadAsStringAsync(cancellationToken);
				var form = HttpUtility.ParseQueryString(body);
				var grantType = form["grant_type"];

				if (grantType == "authorization_code")
				{
					LastCodeVerifier = form["code_verifier"];
					return Json(HttpStatusCode.OK, $$"""{"access_token":"{{InitialAccessToken}}","refresh_token":"{{SyntheticRefreshToken}}","expires_in":3600}""");
				}

				if (grantType == "refresh_token")
				{
					if (RejectRefreshWithInvalidGrant)
					{
						return Json(HttpStatusCode.BadRequest, """{"error":"invalid_grant","error_description":"Token has been expired or revoked."}""");
					}

					lock (_lock)
					{
						RefreshCount++;
					}

					return Json(HttpStatusCode.OK, $$"""{"access_token":"{{RefreshedAccessToken}}","expires_in":3600}""");
				}
			}

			// Validate Bearer token on Drive endpoints
			var bearer = request.Headers.Authorization?.Parameter;
			if (!string.Equals(bearer, RefreshedAccessToken, StringComparison.Ordinal))
			{
				return Json(HttpStatusCode.Unauthorized, """{"error":{"code":401,"message":"Invalid Credentials"}}""");
			}

			// Upload multipart file
			if (request.Method == HttpMethod.Post && uri.AbsolutePath.StartsWith("/upload/drive/v3/files", StringComparison.Ordinal))
			{
				var contentType = request.Content!.Headers.ContentType!.ToString();
				var boundaryMarker = "boundary=";
				var boundary = contentType[(contentType.IndexOf(boundaryMarker, StringComparison.Ordinal) + boundaryMarker.Length)..].Trim('"');
				var rawBody = await request.Content.ReadAsStringAsync(cancellationToken);
				var parts = rawBody.Split($"--{boundary}", StringSplitOptions.RemoveEmptyEntries);

				var metadataPart = ExtractPartBody(parts[0]);
				var payloadPart = ExtractPartBody(parts[1]);

				using var metaDoc = JsonDocument.Parse(metadataPart);
				var name = metaDoc.RootElement.GetProperty("name").GetString()!;
				var appProps = new Dictionary<string, string>(StringComparer.Ordinal);
				if (metaDoc.RootElement.TryGetProperty("appProperties", out var propsEl))
				{
					foreach (var prop in propsEl.EnumerateObject())
					{
						appProps[prop.Name] = prop.Value.GetString()!;
					}
				}

				var payloadBytes = Encoding.UTF8.GetBytes(payloadPart);
				string fileId;
				lock (_lock)
				{
					fileId = $"drive-file-{++_fileSeq}";
					UploadedFiles[fileId] = new StoredDriveFile(fileId, name, payloadBytes, appProps);
				}

				return Json(HttpStatusCode.OK, JsonSerializer.Serialize(new
				{
					id = fileId,
					name,
					size = payloadBytes.Length.ToString(System.Globalization.CultureInfo.InvariantCulture),
					appProperties = appProps,
				}));
			}

			// Create folder
			if (request.Method == HttpMethod.Post && uri.AbsolutePath == "/drive/v3/files")
			{
				lock (_lock)
				{
					_folderId ??= "drive-folder-1";
				}

				return Json(HttpStatusCode.OK, $$"""{"id":"{{_folderId}}","name":"Deck Sync Vault Backups"}""");
			}

			// List files / folders
			if (request.Method == HttpMethod.Get && uri.AbsolutePath == "/drive/v3/files")
			{
				var q = HttpUtility.ParseQueryString(uri.Query)["q"] ?? string.Empty;
				if (q.Contains("application/vnd.google-apps.folder", StringComparison.Ordinal))
				{
					var files = _folderId is null
						? Array.Empty<object>()
						: [new { id = _folderId, name = "Deck Sync Vault Backups" }];
					return Json(HttpStatusCode.OK, JsonSerializer.Serialize(new { files }));
				}

				object[] listedFiles;
				lock (_lock)
				{
					listedFiles = UploadedFiles.Values
						.Select(static f => (object)new
						{
							id = f.Id,
							name = f.Name,
							size = f.Bytes.Length.ToString(System.Globalization.CultureInfo.InvariantCulture),
							appProperties = f.AppProperties,
						})
						.ToArray();
				}

				return Json(HttpStatusCode.OK, JsonSerializer.Serialize(new { files = listedFiles }));
			}

			// Download file bytes
			if (request.Method == HttpMethod.Get && uri.AbsolutePath.StartsWith("/drive/v3/files/", StringComparison.Ordinal))
			{
				var fileId = Uri.UnescapeDataString(uri.AbsolutePath["/drive/v3/files/".Length..]);
				StoredDriveFile? file;
				lock (_lock)
				{
					UploadedFiles.TryGetValue(fileId, out file);
				}

				if (file is null)
				{
					return Json(HttpStatusCode.NotFound, """{"error":{"code":404}}""");
				}

				return new HttpResponseMessage(HttpStatusCode.OK)
				{
					Content = new ByteArrayContent(file.Bytes),
				};
			}

			return Json(HttpStatusCode.NotFound, """{"error":{"code":404}}""");
		}

		private static string ExtractPartBody(string part)
		{
			var marker = "\r\n\r\n";
			var idx = part.IndexOf(marker, StringComparison.Ordinal);
			return idx >= 0 ? part[(idx + marker.Length)..].TrimEnd('\r', '\n') : part.Trim();
		}

		private static HttpResponseMessage Json(HttpStatusCode code, string json) =>
			new(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
	}

	private sealed record StoredDriveFile(
		string Id,
		string Name,
		byte[] Bytes,
		Dictionary<string, string> AppProperties);

	private sealed class SingleHandlerHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
	{
		public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
	}

	private sealed class FakeOAuthConfigFlowContext : IConfigFlowEntryContext
	{
		private readonly FakeOAuthSession _oauth = new();

		public string? EntryTitle => null;

		public IOAuthSession OAuth => _oauth;

		public IHostHttp Http { get; } = new FakeHttp();

		public void SetAuthorizationCode(string code) => _oauth.AuthorizationCode = code;

		private sealed class FakeOAuthSession : IOAuthSession
		{
			public string RedirectUri => "http://127.0.0.1:61594/api/oauth/callback";

			public string State => "oauth-state-nonce-999";

			public string? AuthorizationCode { get; set; }
		}

		private sealed class FakeHttp : IHostHttp
		{
			public string UserAgent => "MacroDeckTestHost/3.1.2";
		}
	}
}
