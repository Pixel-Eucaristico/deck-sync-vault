using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using DeckSyncVault.Plugin.Backups;
using DeckSyncVault.Plugin.HostStorage;
using DeckSyncVault.Plugin.Integration;
using DeckSyncVault.Plugin.Snapshots;
using MacroDeck.Plugin.Testing;
using MacroDeck.Sdk;
using MacroDeck.Sdk.Actions;
using MacroDeck.Sdk.ConfigFlow;
using MacroDeck.Sdk.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NUnit.Framework;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace DeckSyncVault.Plugin.Tests;

[TestFixture]
public sealed class GitHubBackupTests
{
	private const string RepoSlug = "owner-user/private-deck-vault";
	private const string RecoveryKey = "owner-super-secret-recovery-key-2026";
	private static readonly string SyntheticPat = string.Concat("github_pat_", new string('X', 44));
	private static readonly DateTimeOffset FixedUtc = new(2026, 12, 12, 21, 45, 0, TimeSpan.Zero);

	[TestCase("owner-user/private-deck-vault", true, "owner-user", "private-deck-vault")]
	[TestCase("owner-user/private-deck-vault.git", true, "owner-user", "private-deck-vault")]
	[TestCase("https://github.com/owner/repo", false, "", "")]
	[TestCase("user:pass@github.com/owner/repo", false, "", "")]
	[TestCase("owner/..", false, "", "")]
	[TestCase("owner/repo/extra", false, "", "")]
	[TestCase("", false, "", "")]
	public void Parses_and_validates_owner_repository_slugs(
		string input,
		bool expectedValid,
		string expectedOwner,
		string expectedRepo)
	{
		var ok = GitHubBackupCredentials.TryParseOwnerRepository(input, out var owner, out var repo);
		Assert.Multiple(() =>
		{
			Assert.That(ok, Is.EqualTo(expectedValid));
			Assert.That(owner, Is.EqualTo(expectedOwner));
			Assert.That(repo, Is.EqualTo(expectedRepo));
		});
	}

	[Test]
	public async Task Refuses_upload_to_public_github_repository_before_transferring_any_bytes()
	{
		var requests = new List<(HttpMethod Method, string Path)>();
		var handler = new StubHttpMessageHandler((req, _) =>
		{
			requests.Add((req.Method, req.RequestUri!.PathAndQuery));
			return JsonResponse(HttpStatusCode.OK, """{"private":false,"default_branch":"main","permissions":{"push":true,"pull":true}}""");
		});

		var credentials = new GitHubBackupCredentials();
		credentials.Update(CreateConfig());

		var provider = CreateProvider(handler, credentials);
		var snapshot = await BuildSampleSnapshotAsync();
		var cipher = new SnapshotEnvelopeCipher(SnapshotEnvelopeCipher.MinAllowedKdfIterations);
		var envelope = cipher.Seal(snapshot, RecoveryKey);
		var wireBytes = SnapshotEnvelopeCipher.SerializeEnvelope(envelope);

		var ex = Assert.ThrowsAsync<BackupStoreException>(() =>
			provider.UploadSnapshotAsync(envelope, wireBytes));

		Assert.Multiple(() =>
		{
			Assert.That(ex!.ProviderId, Is.EqualTo(GitHubBackupStoreProvider.GitHubProviderId));
			Assert.That(ex.ErrorCode, Is.EqualTo("repository-public"));
			Assert.That(requests, Has.Count.EqualTo(1));
			Assert.That(requests[0].Method, Is.EqualTo(HttpMethod.Get));
			Assert.That(ex.Message, Does.Not.Contain(SyntheticPat));
			Assert.That(ex.Message, Does.Not.Contain(RecoveryKey));
		});
	}

	[Test]
	public async Task Uploads_encrypted_snapshot_to_private_repo_retries_rate_limit_and_emits_zero_secrets()
	{
		var logSink = new InMemoryLogSink();
		using var logger = new LoggerConfiguration().WriteTo.Sink(logSink).CreateLogger();

		var putAttempts = 0;
		string? uploadedBase64Content = null;
		string? uploadedPath = null;
		string? observedAuthScheme = null;
		string? observedApiVersion = null;

		var handler = new StubHttpMessageHandler(async (req, ct) =>
		{
			if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath.EndsWith("/repos/owner-user/private-deck-vault", StringComparison.Ordinal))
			{
				return JsonResponse(HttpStatusCode.OK, """{"private":true,"default_branch":"main","permissions":{"push":true,"pull":true}}""");
			}

			if (req.Method == HttpMethod.Put && req.RequestUri!.AbsolutePath.Contains("/contents/", StringComparison.Ordinal))
			{
				putAttempts++;
				observedAuthScheme = req.Headers.Authorization?.Scheme;
				observedApiVersion = req.Headers.TryGetValues("X-GitHub-Api-Version", out var vals) ? vals.FirstOrDefault() : null;

				if (putAttempts == 1)
				{
					return JsonResponse(HttpStatusCode.TooManyRequests, """{"message":"API rate limit exceeded"}""");
				}

				uploadedPath = req.RequestUri.AbsolutePath;
				var bodyText = await req.Content!.ReadAsStringAsync(ct);
				using var doc = JsonDocument.Parse(bodyText);
				uploadedBase64Content = doc.RootElement.GetProperty("content").GetString();
				return JsonResponse(HttpStatusCode.Created, """{"commit":{"sha":"abc123def456"}}""");
			}

			return JsonResponse(HttpStatusCode.NotFound, """{"message":"Not Found"}""");
		});

		var credentials = new GitHubBackupCredentials();
		credentials.Update(CreateConfig());
		var provider = CreateProvider(handler, credentials, logger);

		var snapshot = await BuildSampleSnapshotAsync();
		var cipher = new SnapshotEnvelopeCipher(SnapshotEnvelopeCipher.MinAllowedKdfIterations);
		var envelope = cipher.Seal(snapshot, RecoveryKey);
		var wireBytes = SnapshotEnvelopeCipher.SerializeEnvelope(envelope);

		var result = await provider.UploadSnapshotAsync(envelope, wireBytes);

		Assert.Multiple(() =>
		{
			Assert.That(putAttempts, Is.EqualTo(2));
			Assert.That(observedAuthScheme, Is.EqualTo("Bearer"));
			Assert.That(observedApiVersion, Is.EqualTo("2022-11-28"));
			Assert.That(result.RemoteRevision, Is.EqualTo("abc123def456"));
			Assert.That(result.Descriptor.ProviderId, Is.EqualTo(GitHubBackupStoreProvider.GitHubProviderId));
			Assert.That(uploadedPath, Does.Contain("/contents/snapshots/2026-12-12/"));
			Assert.That(uploadedBase64Content, Is.Not.Null.And.Not.Empty);
		});

		var committedBytes = Convert.FromBase64String(uploadedBase64Content!);
		var committedText = Encoding.UTF8.GetString(committedBytes);
		Assert.Multiple(() =>
		{
			Assert.That(committedText, Does.Not.Contain("SecretDeckButtonMarker999"));
			Assert.That(committedText, Does.Not.Contain(SyntheticPat));
			Assert.That(committedText, Does.Not.Contain(RecoveryKey));
		});

		var decrypted = await SnapshotEnvelopeCipher.OpenAsync(
			SnapshotEnvelopeCipher.DeserializeEnvelope(committedBytes),
			RecoveryKey);
		Assert.That(decrypted.Manifest.PayloadSha256, Is.EqualTo(snapshot.Manifest.PayloadSha256));

		var allLogs = logSink.RenderAll();
		Assert.That(allLogs, Does.Not.Contain(SyntheticPat));
		Assert.That(allLogs, Does.Not.Contain(RecoveryKey));
	}

	[Test]
	public async Task Config_flow_rejects_public_repo_stores_secrets_encrypted_and_preserves_them_on_reconfigure()
	{
		var repoPrivate = false;
		var handler = new StubHttpMessageHandler((req, _) =>
		{
			var json = repoPrivate
				? """{"private":true,"default_branch":"main","permissions":{"push":true,"pull":true}}"""
				: """{"private":false,"default_branch":"main","permissions":{"push":true,"pull":true}}""";
			return JsonResponse(HttpStatusCode.OK, json);
		});

		var credentials = new GitHubBackupCredentials();
		var provider = CreateProvider(handler, credentials);
		var flow = new GitHubBackupConfigFlow(provider, credentials);

		var startContext = new FakeConfigFlowContext(entryTitle: null);
		var start = await flow.StartAsync(startContext, CancellationToken.None);
		Assert.That(start.Kind, Is.EqualTo(ConfigFlowResultKind.Step));
		Assert.That(start.NextStep!.StepId, Is.EqualTo(GitHubBackupConfigFlow.StepId));

		var publicAttempt = await flow.SubmitAsync(
			GitHubBackupConfigFlow.StepId,
			new Dictionary<string, object?>
			{
				[GitHubBackupConfigFlow.RepositoryField] = RepoSlug,
				[GitHubBackupConfigFlow.BranchField] = "main",
				[GitHubBackupConfigFlow.PersonalAccessTokenField] = SyntheticPat,
				[GitHubBackupConfigFlow.OwnerRecoveryKeyField] = RecoveryKey,
			},
			startContext,
			CancellationToken.None);

		Assert.That(publicAttempt.Kind, Is.EqualTo(ConfigFlowResultKind.Error));
		Assert.That(publicAttempt.FieldErrors, Does.ContainKey(GitHubBackupConfigFlow.RepositoryField));

		// Switch repository to private and complete initial configuration.
		repoPrivate = true;
		var validAttempt = await flow.SubmitAsync(
			GitHubBackupConfigFlow.StepId,
			new Dictionary<string, object?>
			{
				[GitHubBackupConfigFlow.RepositoryField] = RepoSlug,
				[GitHubBackupConfigFlow.BranchField] = "main",
				[GitHubBackupConfigFlow.PathPrefixField] = "vault-backups",
				[GitHubBackupConfigFlow.OriginHostIdField] = "win-main",
				[GitHubBackupConfigFlow.PersonalAccessTokenField] = SyntheticPat,
				[GitHubBackupConfigFlow.OwnerRecoveryKeyField] = RecoveryKey,
			},
			startContext,
			CancellationToken.None);

		Assert.Multiple(() =>
		{
			Assert.That(validAttempt.Kind, Is.EqualTo(ConfigFlowResultKind.Complete));
			Assert.That(validAttempt.Values![GitHubBackupConfigFlow.RepositoryField].IsSecret, Is.False);
			Assert.That(validAttempt.Values[GitHubBackupConfigFlow.PersonalAccessTokenField].IsSecret, Is.True);
			Assert.That(validAttempt.Values[GitHubBackupConfigFlow.OwnerRecoveryKeyField].IsSecret, Is.True);
			Assert.That(validAttempt.Values[GitHubBackupConfigFlow.RepositoryField].Value, Is.EqualTo(RepoSlug));
		});

		// Reconfigure leaving secret fields blank preserves existing secrets and omits them from persisted delta.
		credentials.Update(CreateConfig());
		var reconfigureContext = new FakeConfigFlowContext(entryTitle: $"GitHub ({RepoSlug})");
		var reconfigureResult = await flow.SubmitAsync(
			GitHubBackupConfigFlow.StepId,
			new Dictionary<string, object?>
			{
				[GitHubBackupConfigFlow.RepositoryField] = RepoSlug,
				[GitHubBackupConfigFlow.BranchField] = "backups",
			},
			reconfigureContext,
			CancellationToken.None);

		Assert.Multiple(() =>
		{
			Assert.That(reconfigureResult.Kind, Is.EqualTo(ConfigFlowResultKind.Complete));
			Assert.That(reconfigureResult.Values![GitHubBackupConfigFlow.BranchField].Value, Is.EqualTo("backups"));
			Assert.That(reconfigureResult.Values.ContainsKey(GitHubBackupConfigFlow.PersonalAccessTokenField), Is.False);
			Assert.That(reconfigureResult.Values.ContainsKey(GitHubBackupConfigFlow.OwnerRecoveryKeyField), Is.False);
		});
	}

	[Test]
	public async Task Push_github_backup_action_end_to_end_uploads_encrypted_snapshot_and_records_zero_leak_audit()
	{
		using var fixture = new MacroDeckFixtureBuilder()
			.WithStandardLayout(includeSecretsAndExcluded: true)
			.WithSupported312Migrations();

		var putCount = 0;
		var handler = new StubHttpMessageHandler((req, _) =>
		{
			if (req.Method == HttpMethod.Get)
			{
				return JsonResponse(HttpStatusCode.OK, """{"private":true,"default_branch":"main","permissions":{"push":true,"pull":true}}""");
			}

			if (req.Method == HttpMethod.Put)
			{
				putCount++;
				return JsonResponse(HttpStatusCode.Created, """{"commit":{"sha":"deadbeef1234"}}""");
			}

			return JsonResponse(HttpStatusCode.NotFound, """{"message":"Not Found"}""");
		});

		var logSink = new InMemoryLogSink();
		await using var harness = CreateHarness(fixture, handler, logSink);
		await harness.InitializeIntegrationsAsync();

		// Unconfigured push fails explicitly with NotConfigured.
		var unconfiguredOutcome = await harness.Actions.ExecuteAsync(PushGitHubBackupAction.ActionId);
		Assert.That(unconfiguredOutcome.Succeeded, Is.False);

		// Configure credentials through host config store + ReloadEntriesAsync (as host does after ConfigFlow).
		var creds = harness.Services.GetRequiredService<GitHubBackupCredentials>();
		creds.Update(CreateConfig());

		var pushOutcome = await harness.Actions.ExecuteAsync(
			PushGitHubBackupAction.ActionId,
			new Dictionary<string, object?> { ["reason"] = "E02 integration push" });

		Assert.Multiple(() =>
		{
			Assert.That(pushOutcome.Succeeded, Is.True);
			Assert.That(putCount, Is.EqualTo(1));
		});

		var auditFile = Path.Combine(fixture.PluginDataDirectory, "audit", "sync-audit.jsonl");
		Assert.That(File.Exists(auditFile), Is.True);

		var auditLines = await File.ReadAllLinesAsync(auditFile);
		Assert.That(auditLines, Is.Not.Empty);

		var successLine = auditLines[^1];
		Assert.Multiple(() =>
		{
			Assert.That(successLine, Does.Contain("\"operation\":\"backup-push\""));
			Assert.That(successLine, Does.Contain("\"outcome\":\"succeeded\""));
			Assert.That(successLine, Does.Contain("\"providerId\":\"github\""));
			Assert.That(successLine, Does.Contain("\"verifiedZeroExclusions\":true"));
			Assert.That(successLine, Does.Not.Contain(SyntheticPat));
			Assert.That(successLine, Does.Not.Contain(RecoveryKey));
		});

		var renderedLogs = string.Join('\n', harness.Logs.Events.Select(static e => e.Message));
		Assert.That(renderedLogs, Is.Not.Empty);
		Assert.That(renderedLogs, Does.Not.Contain(SyntheticPat));
		Assert.That(renderedLogs, Does.Not.Contain(RecoveryKey));
	}

	[Test]
	public async Task Push_github_backup_action_aborts_before_network_when_host_schema_is_unrecognized()
	{
		using var fixture = new MacroDeckFixtureBuilder()
			.WithStandardLayout(includeSecretsAndExcluded: true)
			.WithDatabaseMigrations("20261017111127_Initial", "20270909090909_UnknownFutureSchema");

		var httpCalls = 0;
		var handler = new StubHttpMessageHandler((_, _) =>
		{
			httpCalls++;
			return JsonResponse(HttpStatusCode.OK, """{"private":true}""");
		});

		await using var harness = CreateHarness(fixture, handler);
		await harness.InitializeIntegrationsAsync();

		harness.Services.GetRequiredService<GitHubBackupCredentials>().Update(CreateConfig());

		var outcome = await harness.Actions.ExecuteAsync(PushGitHubBackupAction.ActionId);
		Assert.Multiple(() =>
		{
			Assert.That(outcome.Succeeded, Is.False);
			Assert.That(httpCalls, Is.EqualTo(0));
		});

		var auditFile = Path.Combine(fixture.PluginDataDirectory, "audit", "sync-audit.jsonl");
		Assert.That(File.Exists(auditFile), Is.True);
		var auditText = await File.ReadAllTextAsync(auditFile);
		Assert.That(auditText, Does.Contain("\"operation\":\"backup-push\""));
		Assert.That(auditText, Does.Contain("\"outcome\":\"failed\""));
		Assert.That(auditText, Does.Contain("HostVersionMismatchException"));
	}

	private static PluginTestHarness CreateHarness(
		MacroDeckFixtureBuilder fixture,
		HttpMessageHandler handler,
		InMemoryLogSink? logSink = null) =>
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
				gh =>
				{
					gh.ApiBaseUri = new Uri("https://api.github.test/");
					gh.InitialRetryDelay = TimeSpan.Zero;
					gh.MaxRetries = 2;
				});

			builder.Services.AddSingleton<IHttpClientFactory>(new SingleHandlerHttpClientFactory(handler));
			builder.Services.AddSingleton(new SnapshotEnvelopeCipher(SnapshotEnvelopeCipher.MinAllowedKdfIterations));
			if (logSink is not null)
			{
				builder.Services.AddSingleton<ILogger>(new LoggerConfiguration().WriteTo.Sink(logSink).CreateLogger());
			}
		});

	private static GitHubBackupStoreProvider CreateProvider(
		HttpMessageHandler handler,
		GitHubBackupCredentials credentials,
		ILogger? logger = null) =>
		new(
			new SingleHandlerHttpClientFactory(handler),
			credentials,
			Options.Create(new GitHubBackupOptions
			{
				ApiBaseUri = new Uri("https://api.github.test/"),
				InitialRetryDelay = TimeSpan.Zero,
				MaxRetries = 2,
			}),
			new FixedTimeProvider(FixedUtc),
			logger ?? Logger.None);

	private static GitHubBackupConfigSnapshot CreateConfig() => new(
		EntryId: Guid.Parse("11111111-2222-3333-4444-555555555555"),
		Owner: "owner-user",
		Repository: "private-deck-vault",
		Branch: "main",
		PathPrefix: "snapshots",
		OriginHostId: "windows-kvm",
		PersonalAccessToken: SyntheticPat,
		OwnerRecoveryKey: RecoveryKey);

	private static Task<CanonicalSnapshot> BuildSampleSnapshotAsync() =>
		CanonicalSnapshotPackager.BuildFromItemsAsync(
			snapshotId: "20261212T214500Z-gh000001",
			createdUtc: FixedUtc,
			originHostId: "windows-kvm",
			hostSchemaVersion: "20261127204435_AddDeviceStarterProfilePending",
			hostPlatform: "win-x64",
			rawItems:
			[
				("scripts/secret-marker.json", Encoding.UTF8.GetBytes("""{"label":"SecretDeckButtonMarker999"}""")),
			]);

	private static HttpResponseMessage JsonResponse(HttpStatusCode statusCode, string json) =>
		new(statusCode)
		{
			Content = new StringContent(json, Encoding.UTF8, "application/json"),
		};

	private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder)
		: HttpMessageHandler
	{
		public StubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> syncResponder)
			: this((req, ct) => Task.FromResult(syncResponder(req, ct)))
		{
		}

		protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
			responder(request, cancellationToken);
	}

	private sealed class SingleHandlerHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
	{
		public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
	}

	private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
	{
		public override DateTimeOffset GetUtcNow() => utcNow;
	}

	private sealed class InMemoryLogSink : ILogEventSink
	{
		private readonly Lock _lock = new();
		private readonly List<string> _messages = [];

		public void Emit(LogEvent logEvent)
		{
			lock (_lock)
			{
				_messages.Add(logEvent.RenderMessage(CultureInfo.InvariantCulture));
			}
		}

		public string RenderAll()
		{
			lock (_lock)
			{
				return string.Join('\n', _messages);
			}
		}
	}

	private sealed class FakeConfigFlowContext(string? entryTitle) : IConfigFlowEntryContext
	{
		public string? EntryTitle { get; } = entryTitle;

		public IOAuthSession OAuth => throw new NotSupportedException();

		public IHostHttp Http { get; } = new FakeHttp();

		private sealed class FakeHttp : IHostHttp
		{
			public string UserAgent => "MacroDeckTestHost/3.1.2";
		}
	}
}
