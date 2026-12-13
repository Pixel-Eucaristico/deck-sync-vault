using System.Text.Json;
using DeckSyncVault.Plugin.HostStorage;
using DeckSyncVault.Plugin.Integration;
using MacroDeck.Plugin.Protocol.Capabilities.Issues;
using MacroDeck.Plugin.Testing;
using MacroDeck.Sdk.Decks;
using MacroDeck.Sdk.Notifications;
using MacroDeck.Sdk.Widgets;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;

namespace DeckSyncVault.Plugin.Tests;

[TestFixture]
public sealed class PluginIntegrationTests
{
	private static PluginTestHarness CreateHarness(Action<HostStorageOptions>? configure = null) =>
		PluginTestHarness.Create(builder =>
		{
			builder
				.UseLocalization(Strings.LocalizationCatalog)
				.RegisterIntegration<PluginIntegration>();

			builder.Services.AddDeckSyncVaultHostStorage(configure);
		});

	[Test]
	public async Task Initializes_gracefully_and_surfaces_issue_when_host_data_is_missing()
	{
		var missingHostDir = Path.Combine(Path.GetTempPath(), "missing-host-" + Guid.NewGuid().ToString("N"));
		await using var harness = CreateHarness(opts => opts.HostDataDirectoryOverride = missingHostDir);

		await harness.InitializeIntegrationsAsync();

		var issuesOutcome = await harness.Issues.GetIssuesAsync();
		Assert.That(issuesOutcome.Succeeded, Is.True);
		var issueList = issuesOutcome.DataAs<IssueListResult>();
		Assert.That(issueList, Is.Not.Null);
		Assert.That(issueList!.Issues, Has.Count.EqualTo(1));
		Assert.That(issueList.Issues[0].Id, Is.EqualTo("host-data-missing"));
	}

	[Test]
	public async Task Create_pre_change_snapshot_action_succeeds_for_valid_host_fixture()
	{
		using var fixture = new MacroDeckFixtureBuilder()
			.WithStandardLayout()
			.WithSupported312Migrations();

		await using var harness = CreateHarness(opts =>
		{
			opts.HostDataDirectoryOverride = fixture.HostRootDirectory;
			opts.PluginDataDirectoryOverride = fixture.PluginDataDirectory;
		});

		await harness.InitializeIntegrationsAsync();

		var issuesOutcome = await harness.Issues.GetIssuesAsync();
		Assert.That(issuesOutcome.DataAs<IssueListResult>()!.Issues, Is.Empty);

		var outcome = await harness.Actions.ExecuteAsync(
			"create-pre-change-snapshot",
			new Dictionary<string, object?> { ["reason"] = "Integration test" });

		Assert.That(outcome.Succeeded, Is.True);

		var store = harness.Services.GetRequiredService<PreChangeSnapshotStore>();
		Assert.That(store.ListSnapshotDirectories(), Has.Count.EqualTo(1));
	}

	[Test]
	public async Task Create_pre_change_snapshot_action_fails_explicitly_when_host_version_mismatches()
	{
		using var fixture = new MacroDeckFixtureBuilder()
			.WithStandardLayout()
			.WithSupported312Migrations()
			.WithDatabaseMigrations("20270301000000_UnsupportedSchema");

		await using var harness = CreateHarness(opts =>
		{
			opts.HostDataDirectoryOverride = fixture.HostRootDirectory;
			opts.PluginDataDirectoryOverride = fixture.PluginDataDirectory;
		});

		await harness.InitializeIntegrationsAsync();

		var issuesOutcome = await harness.Issues.GetIssuesAsync();
		var issueList = issuesOutcome.DataAs<IssueListResult>()!;
		Assert.That(issueList.Issues, Has.Count.EqualTo(1));
		Assert.That(issueList.Issues[0].Id, Is.EqualTo("host-version-mismatch"));

		var outcome = await harness.Actions.ExecuteAsync(
			"create-pre-change-snapshot",
			new Dictionary<string, object?>());

		Assert.That(outcome.Succeeded, Is.False);
		Assert.That(outcome.Error, Is.Not.Null);

		var store = harness.Services.GetRequiredService<PreChangeSnapshotStore>();
		Assert.That(store.ListSnapshotDirectories(), Is.Empty);
	}

	[Test]
	public async Task Create_pre_change_snapshot_action_fails_when_host_data_is_missing()
	{
		var missingHostDir = Path.Combine(Path.GetTempPath(), "missing-host-" + Guid.NewGuid().ToString("N"));
		await using var harness = CreateHarness(opts => opts.HostDataDirectoryOverride = missingHostDir);

		await harness.InitializeIntegrationsAsync();

		var outcome = await harness.Actions.ExecuteAsync(
			"create-pre-change-snapshot",
			new Dictionary<string, object?>());

		Assert.That(outcome.Succeeded, Is.False);
		Assert.That(outcome.Error, Is.Not.Null);
	}

	[Test]
	public async Task Resolve_issue_clears_host_data_missing_once_valid_host_appears()
	{
		using var fixture = new MacroDeckFixtureBuilder();
		var missingSubdir = Path.Combine(fixture.RootDirectory, "DeferredHost");

		await using var harness = CreateHarness(opts => opts.HostDataDirectoryOverride = missingSubdir);
		await harness.InitializeIntegrationsAsync();

		var beforeResolve = await harness.Issues.GetIssuesAsync();
		Assert.That(beforeResolve.DataAs<IssueListResult>()!.Issues, Has.Count.EqualTo(1));

		var stillMissingOutcome = await harness.Issues.ResolveAsync(new IssueResolveArguments { IssueId = "host-data-missing" });
		Assert.That(stillMissingOutcome.Succeeded, Is.True);
		var stillMissingResult = stillMissingOutcome.DataAs<IssueResolveResult>();
		Assert.That(stillMissingResult, Is.Not.Null);
		Assert.That(stillMissingResult!.Success, Is.False);
		Assert.That(stillMissingResult.Message?.Literal, Does.Contain("was not found"));

		var unknownOutcome = await harness.Issues.ResolveAsync(new IssueResolveArguments { IssueId = "nonexistent-issue" });
		Assert.That(unknownOutcome.Succeeded, Is.False);
		Assert.That(unknownOutcome.Error, Is.Not.Null);

		Directory.CreateDirectory(missingSubdir);
		var deferredBuilder = new MacroDeckFixtureBuilder();
		try
		{
			deferredBuilder.WithStandardLayout().WithSupported312Migrations();
			CopyDirectory(deferredBuilder.HostRootDirectory, missingSubdir);
		}
		finally
		{
			deferredBuilder.Dispose();
		}

		var resolvedOutcome = await harness.Issues.ResolveAsync(new IssueResolveArguments { IssueId = "host-data-missing" });
		Assert.That(resolvedOutcome.Succeeded, Is.True);
		Assert.That(resolvedOutcome.DataAs<IssueResolveResult>()!.Success, Is.True);

		var afterResolve = await harness.Issues.GetIssuesAsync();
		Assert.That(afterResolve.DataAs<IssueListResult>()!.Issues, Is.Empty);
	}

	[Test]
	public async Task Resolve_issue_returns_version_mismatch_message_when_schema_is_unsupported()
	{
		using var fixture = new MacroDeckFixtureBuilder()
			.WithStandardLayout()
			.WithSupported312Migrations()
			.WithDatabaseMigrations("20270301000000_UnsupportedSchema");

		await using var harness = CreateHarness(opts => opts.HostDataDirectoryOverride = fixture.HostRootDirectory);
		await harness.InitializeIntegrationsAsync();

		var failedOutcome = await harness.Issues.ResolveAsync(new IssueResolveArguments { IssueId = "host-version-mismatch" });
		Assert.That(failedOutcome.Succeeded, Is.True);
		var failedResult = failedOutcome.DataAs<IssueResolveResult>();
		Assert.That(failedResult, Is.Not.Null);
		Assert.That(failedResult!.Success, Is.False);
		Assert.That(failedResult.Message?.Literal, Does.Contain("unrecognized"));
	}

	[Test]
	public async Task Apply_test_button_commits_button_opens_restart_dialog_surfaces_issue_and_writes_telemetry()
	{
		using var fixture = new MacroDeckFixtureBuilder()
			.WithStandardLayout(includeSecretsAndExcluded: true)
			.WithSupported312Migrations();

		var keysBefore = await File.ReadAllBytesAsync(Path.Combine(fixture.HostRootDirectory, "keys", "host-identity.pem"));
		var pairingsBefore = await File.ReadAllBytesAsync(Path.Combine(fixture.HostRootDirectory, "companion-app", "pairings.json"));

		await using var harness = CreateHarness(opts =>
		{
			opts.HostDataDirectoryOverride = fixture.HostRootDirectory;
			opts.PluginDataDirectoryOverride = fixture.PluginDataDirectory;
		});

		harness.Context.Deck.SeedProfiles(new DeckProfile { Id = "78431ebb-0ebd-4767-86ca-3ba89997f6b0", Label = "Main" });
		harness.Context.Deck.SeedFolders(new DeckFolder { Id = "folder-root", Label = "Home", ProfileId = "78431ebb-0ebd-4767-86ca-3ba89997f6b0" });

		await harness.InitializeIntegrationsAsync();

		var outcome = await harness.Actions.ExecuteAsync(
			"apply-test-button",
			new Dictionary<string, object?>
			{
				["label"] = "Harness Test Button",
				["positionX"] = 1,
				["positionY"] = 0,
				["backgroundColor"] = "#2563eb",
			});

		Assert.That(outcome.Succeeded, Is.True);

		// Profile updated on disk with the new ActionButton.
		var profilePath = Path.Combine(fixture.DataDirectory, "profiles", "78431ebb-0ebd-4767-86ca-3ba89997f6b0.json");
		using var profileDoc = JsonDocument.Parse(await File.ReadAllTextAsync(profilePath));
		var widgets = profileDoc.RootElement.GetProperty("folders")[0].GetProperty("widgets");
		Assert.That(widgets.GetArrayLength(), Is.EqualTo(1));
		Assert.That(widgets[0].GetProperty("type").GetString(), Is.EqualTo("ActionButton"));
		Assert.That(widgets[0].GetProperty("positionX").GetInt32(), Is.EqualTo(1));
		Assert.That(widgets[0].GetProperty("positionY").GetInt32(), Is.EqualTo(0));

		// Pre-change snapshot captured and local secrets untouched.
		var store = harness.Services.GetRequiredService<PreChangeSnapshotStore>();
		Assert.That(store.ListSnapshotDirectories(), Has.Count.EqualTo(1));
		Assert.That(await File.ReadAllBytesAsync(Path.Combine(fixture.HostRootDirectory, "keys", "host-identity.pem")), Is.EqualTo(keysBefore));
		Assert.That(await File.ReadAllBytesAsync(Path.Combine(fixture.HostRootDirectory, "companion-app", "pairings.json")), Is.EqualTo(pairingsBefore));

		// AD-3 restart confirmation dialog opened via INotificationService + host-restart-required issue surfaced.
		Assert.That(harness.Context.NotificationService.Shown, Has.Count.EqualTo(1));
		var shownDialog = harness.Context.NotificationService.Shown[0];
		Assert.Multiple(() =>
		{
			Assert.That(shownDialog.Options.Popup, Is.EqualTo(NotificationPopup.Dialog));
			Assert.That(shownDialog.Options.Severity, Is.EqualTo(NotificationSeverity.Warning));
			Assert.That(shownDialog.Options.Target, Is.EqualTo(NotificationTarget.AdminUi));
		});

		var issues = (await harness.Issues.GetIssuesAsync()).DataAs<IssueListResult>()!.Issues;
		Assert.That(issues.Select(static i => i.Id), Does.Contain(PluginIntegration.HostRestartRequiredIssueId));

		// Resolving host-restart-required clears the reminder cleanly.
		var resolveOutcome = await harness.Issues.ResolveAsync(
			new IssueResolveArguments { IssueId = PluginIntegration.HostRestartRequiredIssueId });
		Assert.That(resolveOutcome.DataAs<IssueResolveResult>()!.Success, Is.True);
		Assert.That((await harness.Issues.GetIssuesAsync()).DataAs<IssueListResult>()!.Issues, Is.Empty);

		// Audit JSONL and Serilog logs contain apply latency and snapshot telemetry.
		var auditPath = Path.Combine(fixture.PluginDataDirectory, "audit", "sync-audit.jsonl");
		var auditText = await File.ReadAllTextAsync(auditPath);
		Assert.That(auditText, Does.Contain("\"operation\":\"apply\""));
		Assert.That(auditText, Does.Contain("\"applyStartedUtc\""));
		Assert.That(auditText, Does.Contain("\"applyVerifiedUtc\""));
		Assert.That(auditText, Does.Contain("\"reloadOutcome\":\"restart-confirmation-required\""));
		Assert.That(harness.Logs.WithProperty("Operation", "apply"), Has.Count.EqualTo(1));
		Assert.That(harness.Logs.WithProperty("ReloadOutcome", "restart-confirmation-required"), Has.Count.EqualTo(1));
		Assert.That(harness.Logs.WithProperty("Operation", "snapshot"), Has.Count.EqualTo(1));
	}

	[Test]
	public async Task Apply_test_button_aborts_untouched_when_host_schema_mismatches()
	{
		using var fixture = new MacroDeckFixtureBuilder()
			.WithStandardLayout()
			.WithSupported312Migrations()
			.WithDatabaseMigrations("20270401000000_UnsupportedSchema");

		var profilePath = Path.Combine(fixture.DataDirectory, "profiles", "78431ebb-0ebd-4767-86ca-3ba89997f6b0.json");
		var originalBytes = await File.ReadAllBytesAsync(profilePath);

		await using var harness = CreateHarness(opts =>
		{
			opts.HostDataDirectoryOverride = fixture.HostRootDirectory;
			opts.PluginDataDirectoryOverride = fixture.PluginDataDirectory;
		});

		await harness.InitializeIntegrationsAsync();

		var outcome = await harness.Actions.ExecuteAsync(
			"apply-test-button",
			new Dictionary<string, object?> { ["label"] = "Should Abort" });

		var actualBytes = await File.ReadAllBytesAsync(profilePath);
		Assert.Multiple(() =>
		{
			Assert.That(outcome.Succeeded, Is.False);
			Assert.That(outcome.Error, Is.Not.Null);
			Assert.That(actualBytes, Is.EqualTo(originalBytes));
			Assert.That(harness.Services.GetRequiredService<PreChangeSnapshotStore>().ListSnapshotDirectories(), Is.Empty);
		});
	}

	[Test]
	public async Task Apply_test_button_rejects_invalid_coordinates()
	{
		using var fixture = new MacroDeckFixtureBuilder()
			.WithStandardLayout()
			.WithSupported312Migrations();

		await using var harness = CreateHarness(opts =>
		{
			opts.HostDataDirectoryOverride = fixture.HostRootDirectory;
			opts.PluginDataDirectoryOverride = fixture.PluginDataDirectory;
		});

		await harness.InitializeIntegrationsAsync();

		var outcome = await harness.Actions.ExecuteAsync(
			"apply-test-button",
			new Dictionary<string, object?> { ["positionX"] = -1 });

		Assert.That(outcome.Succeeded, Is.False);
		Assert.That(outcome.Error, Is.Not.Null);
	}

	[Test]
	public async Task Startup_recovers_incomplete_apply_journal_and_surfaces_issue_when_recovery_fails()
	{
		using var fixture = new MacroDeckFixtureBuilder()
			.WithStandardLayout()
			.WithSupported312Migrations();

		var profilePath = Path.Combine(fixture.DataDirectory, "profiles", "78431ebb-0ebd-4767-86ca-3ba89997f6b0.json");
		var originalBytes = await File.ReadAllBytesAsync(profilePath);

		// First harness creates a valid snapshot, then we simulate a crashed committing journal with corrupted profile.
		string snapshotDir;
		string snapshotId;
		await using (var setupHarness = CreateHarness(opts =>
		{
			opts.HostDataDirectoryOverride = fixture.HostRootDirectory;
			opts.PluginDataDirectoryOverride = fixture.PluginDataDirectory;
		}))
		{
			await setupHarness.InitializeIntegrationsAsync();
			var snapshot = await setupHarness.Services
				.GetRequiredService<HostStateAdapter>()
				.CreatePreChangeSnapshotAsync("pre-crash");
			snapshotDir = snapshot.SnapshotDirectory;
			snapshotId = snapshot.SnapshotId;
		}

		// Corrupt the profile and plant an incomplete committing journal.
		await File.WriteAllTextAsync(profilePath, """{"id":"corrupted"}""");
		var stagingDir = Path.Combine(fixture.PluginDataDirectory, "apply-staging", "crash1234567");
		Directory.CreateDirectory(stagingDir);
		await File.WriteAllTextAsync(
			Path.Combine(stagingDir, StagedApplyCoordinator.JournalFileName),
			JsonSerializer.Serialize(new
			{
				formatVersion = 1,
				applyId = "crash1234567",
				snapshotId,
				snapshotDirectory = snapshotDir,
				hostRootDirectory = fixture.HostRootDirectory,
				targetDataDirectory = fixture.DataDirectory,
				status = "committing",
				startedAtUtc = DateTimeOffset.UtcNow,
				updatedAtUtc = DateTimeOffset.UtcNow,
				entries = new[]
				{
					new
					{
						relativePathUnderData = "profiles/78431ebb-0ebd-4767-86ca-3ba89997f6b0.json",
						delete = false,
						existedBeforeApply = true,
					},
				},
			}));

		// Restarting plugin recovers the interrupted apply automatically on InitializeIntegrationsAsync.
		await using (var recoveryHarness = CreateHarness(opts =>
		{
			opts.HostDataDirectoryOverride = fixture.HostRootDirectory;
			opts.PluginDataDirectoryOverride = fixture.PluginDataDirectory;
		}))
		{
			await recoveryHarness.InitializeIntegrationsAsync();

			Assert.That(await File.ReadAllBytesAsync(profilePath), Is.EqualTo(originalBytes));
			Assert.That((await recoveryHarness.Issues.GetIssuesAsync()).DataAs<IssueListResult>()!.Issues, Is.Empty);
		}

		// Now plant an unrecoverable journal pointing to a missing snapshot and verify apply-rollback-failed issue surfaces.
		var unrecoverableDir = Path.Combine(fixture.PluginDataDirectory, "apply-staging", "bad999999999");
		Directory.CreateDirectory(unrecoverableDir);
		await File.WriteAllTextAsync(
			Path.Combine(unrecoverableDir, StagedApplyCoordinator.JournalFileName),
			JsonSerializer.Serialize(new
			{
				formatVersion = 1,
				applyId = "bad999999999",
				snapshotId = "missing-snap",
				snapshotDirectory = Path.Combine(fixture.PluginDataDirectory, "snapshots", "does-not-exist"),
				hostRootDirectory = fixture.HostRootDirectory,
				targetDataDirectory = fixture.DataDirectory,
				status = "committing",
				startedAtUtc = DateTimeOffset.UtcNow,
				updatedAtUtc = DateTimeOffset.UtcNow,
				entries = Array.Empty<object>(),
			}));

		await using var failedRecoveryHarness = CreateHarness(opts =>
		{
			opts.HostDataDirectoryOverride = fixture.HostRootDirectory;
			opts.PluginDataDirectoryOverride = fixture.PluginDataDirectory;
		});

		await failedRecoveryHarness.InitializeIntegrationsAsync();
		var issues = (await failedRecoveryHarness.Issues.GetIssuesAsync()).DataAs<IssueListResult>()!.Issues;
		Assert.That(issues.Select(static i => i.Id), Does.Contain(PluginIntegration.ApplyRollbackFailedIssueId));
	}

	[Test]
	public async Task Apply_test_button_surfaces_explicit_error_and_issue_when_audit_log_cannot_be_written()
	{
		using var fixture = new MacroDeckFixtureBuilder()
			.WithStandardLayout()
			.WithSupported312Migrations();

		// Block creation of audit/ directory with a file of the same name.
		await File.WriteAllTextAsync(Path.Combine(fixture.PluginDataDirectory, "audit"), "blocked");

		await using var harness = CreateHarness(opts =>
		{
			opts.HostDataDirectoryOverride = fixture.HostRootDirectory;
			opts.PluginDataDirectoryOverride = fixture.PluginDataDirectory;
		});

		await harness.InitializeIntegrationsAsync();

		var outcome = await harness.Actions.ExecuteAsync(
			"apply-test-button",
			new Dictionary<string, object?> { ["label"] = "Audit Blocked" });

		Assert.That(outcome.Succeeded, Is.False);
		var issues = (await harness.Issues.GetIssuesAsync()).DataAs<IssueListResult>()!.Issues;
		Assert.That(issues.Select(static i => i.Id), Does.Contain(PluginIntegration.AuditLogFailedIssueId));
	}

	[Test]
	public async Task Apply_test_button_reports_live_reloaded_without_restart_dialog_when_host_reflects_widget()
	{
		using var fixture = new MacroDeckFixtureBuilder()
			.WithStandardLayout()
			.WithSupported312Migrations();

		await using var harness = CreateHarness(opts =>
		{
			opts.HostDataDirectoryOverride = fixture.HostRootDirectory;
			opts.PluginDataDirectoryOverride = fixture.PluginDataDirectory;
		});

		harness.Context.Deck.SeedProfiles(new DeckProfile { Id = "78431ebb-0ebd-4767-86ca-3ba89997f6b0", Label = "Main" });
		harness.Context.Deck.SeedFolders(new DeckFolder { Id = "folder-root", Label = "Home", ProfileId = "78431ebb-0ebd-4767-86ca-3ba89997f6b0" });
		harness.Context.Widgets.Seed(new WidgetTargetInfo
		{
			Id = ProfileButtonMutator.DefaultTestButtonId,
			Label = "Live Synced Button",
			Location = "Main / Home",
			Type = ProfileButtonMutator.ActionButtonWidgetType,
		});

		await harness.InitializeIntegrationsAsync();

		var outcome = await harness.Actions.ExecuteAsync(
			"apply-test-button",
			new Dictionary<string, object?> { ["label"] = "Live Synced Button" });

		Assert.Multiple(() =>
		{
			Assert.That(outcome.Succeeded, Is.True);
			Assert.That(harness.Context.NotificationService.Shown, Is.Empty);
			Assert.That(harness.Logs.WithProperty("ReloadOutcome", "live-reloaded"), Has.Count.EqualTo(1));
		});

		var issues = (await harness.Issues.GetIssuesAsync()).DataAs<IssueListResult>()!.Issues;
		Assert.That(issues, Is.Empty);
	}

	[Test]
	public async Task Apply_test_button_reports_restart_required_when_updating_existing_loaded_widget_with_unchanged_label()
	{
		using var fixture = new MacroDeckFixtureBuilder()
			.WithStandardLayout()
			.WithSupported312Migrations();

		// Pre-populate the profile with DefaultTestButtonId already present with label "Same Label".
		var existingProfile =
			$$"""
			{
			  "id": "78431ebb-0ebd-4767-86ca-3ba89997f6b0",
			  "name": "Main",
			  "order": 0,
			  "layoutType": "Grid",
			  "defaultColumns": 5,
			  "defaultRows": 3,
			  "folders": [
			    {
			      "id": "folder-root",
			      "name": "Home",
			      "order": 0,
			      "isDefault": true,
			      "widgets": [
			        {
			          "id": "{{ProfileButtonMutator.DefaultTestButtonId}}",
			          "type": "ActionButton",
			          "positionX": 0,
			          "positionY": 0,
			          "width": 1,
			          "height": 1,
			          "data": "{\"label\":\"Same Label\",\"backgroundColor\":\"#2563eb\",\"labelColor\":\"#ffffff\"}",
			          "isPinned": false,
			          "pinScope": "Profile"
			        }
			      ]
			    }
			  ]
			}
			""";
		fixture.WriteFileUnderData("profiles/78431ebb-0ebd-4767-86ca-3ba89997f6b0.json", existingProfile);

		await using var harness = CreateHarness(opts =>
		{
			opts.HostDataDirectoryOverride = fixture.HostRootDirectory;
			opts.PluginDataDirectoryOverride = fixture.PluginDataDirectory;
		});

		harness.Context.Deck.SeedProfiles(new DeckProfile { Id = "78431ebb-0ebd-4767-86ca-3ba89997f6b0", Label = "Main" });
		harness.Context.Deck.SeedFolders(new DeckFolder { Id = "folder-root", Label = "Home", ProfileId = "78431ebb-0ebd-4767-86ca-3ba89997f6b0" });
		harness.Context.Widgets.Seed(new WidgetTargetInfo
		{
			Id = ProfileButtonMutator.DefaultTestButtonId,
			Label = "Same Label",
			Location = "Main / Home",
			Type = ProfileButtonMutator.ActionButtonWidgetType,
		});

		await harness.InitializeIntegrationsAsync();

		// Update positionX and backgroundColor while keeping the same label.
		var outcome = await harness.Actions.ExecuteAsync(
			"apply-test-button",
			new Dictionary<string, object?>
			{
				["label"] = "Same Label",
				["positionX"] = 3,
				["positionY"] = 2,
				["backgroundColor"] = "#16a34a",
			});

		Assert.Multiple(() =>
		{
			Assert.That(outcome.Succeeded, Is.True);
			Assert.That(harness.Logs.WithProperty("ReloadOutcome", "restart-confirmation-required"), Has.Count.EqualTo(1));
			Assert.That(harness.Context.NotificationService.Shown, Has.Count.EqualTo(1));
		});

		var issues = (await harness.Issues.GetIssuesAsync()).DataAs<IssueListResult>()!.Issues;
		Assert.That(issues.Select(static i => i.Id), Does.Contain(PluginIntegration.HostRestartRequiredIssueId));
	}

	[Test]
	public async Task Concurrent_apply_test_button_calls_serialize_profile_prepare_and_apply_without_losing_updates()
	{
		using var fixture = new MacroDeckFixtureBuilder()
			.WithStandardLayout()
			.WithSupported312Migrations();

		// Profile with two folders in the SAME JSON file so concurrent applies edit the same file.
		var twoFolderProfile =
			"""
			{
			  "id": "78431ebb-0ebd-4767-86ca-3ba89997f6b0",
			  "name": "Main",
			  "order": 0,
			  "layoutType": "Grid",
			  "defaultColumns": 5,
			  "defaultRows": 3,
			  "folders": [
			    {
			      "id": "folder-a",
			      "name": "Folder A",
			      "order": 0,
			      "isDefault": true,
			      "widgets": []
			    },
			    {
			      "id": "folder-b",
			      "name": "Folder B",
			      "order": 1,
			      "isDefault": false,
			      "widgets": []
			    }
			  ]
			}
			""";
		fixture.WriteFileUnderData("profiles/78431ebb-0ebd-4767-86ca-3ba89997f6b0.json", twoFolderProfile);

		await using var harness = CreateHarness(opts =>
		{
			opts.HostDataDirectoryOverride = fixture.HostRootDirectory;
			opts.PluginDataDirectoryOverride = fixture.PluginDataDirectory;
		});

		await harness.InitializeIntegrationsAsync();

		var taskA = harness.Actions.ExecuteAsync(
			"apply-test-button",
			new Dictionary<string, object?>
			{
				["folderId"] = "folder-a",
				["label"] = "Button A",
				["positionX"] = 0,
				["positionY"] = 0,
			});

		var taskB = harness.Actions.ExecuteAsync(
			"apply-test-button",
			new Dictionary<string, object?>
			{
				["folderId"] = "folder-b",
				["label"] = "Button B",
				["positionX"] = 1,
				["positionY"] = 1,
			});

		var outcomes = await Task.WhenAll(taskA, taskB);
		Assert.That(outcomes.All(static o => o.Succeeded), Is.True);

		var profilePath = Path.Combine(fixture.DataDirectory, "profiles", "78431ebb-0ebd-4767-86ca-3ba89997f6b0.json");
		using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(profilePath));
		var folders = doc.RootElement.GetProperty("folders");
		var folderAWidgets = folders[0].GetProperty("widgets");
		var folderBWidgets = folders[1].GetProperty("widgets");

		Assert.Multiple(() =>
		{
			Assert.That(folderAWidgets.GetArrayLength(), Is.EqualTo(1));
			Assert.That(folderBWidgets.GetArrayLength(), Is.EqualTo(1));
			Assert.That(folderAWidgets[0].GetProperty("data").GetString(), Does.Contain("Button A"));
			Assert.That(folderBWidgets[0].GetProperty("data").GetString(), Does.Contain("Button B"));
		});
	}

	[Test]
	public async Task Create_pre_change_snapshot_surfaces_audit_log_failure_and_clears_issue_on_subsequent_success()
	{
		using var fixture = new MacroDeckFixtureBuilder()
			.WithStandardLayout()
			.WithSupported312Migrations();

		var blockingAuditFile = Path.Combine(fixture.PluginDataDirectory, "audit");
		await File.WriteAllTextAsync(blockingAuditFile, "blocked");

		await using var harness = CreateHarness(opts =>
		{
			opts.HostDataDirectoryOverride = fixture.HostRootDirectory;
			opts.PluginDataDirectoryOverride = fixture.PluginDataDirectory;
		});

		await harness.InitializeIntegrationsAsync();

		var failedOutcome = await harness.Actions.ExecuteAsync(
			"create-pre-change-snapshot",
			new Dictionary<string, object?> { ["reason"] = "audit-blocked" });

		Assert.That(failedOutcome.Succeeded, Is.False);
		var issuesAfterFail = (await harness.Issues.GetIssuesAsync()).DataAs<IssueListResult>()!.Issues;
		Assert.That(issuesAfterFail.Select(static i => i.Id), Does.Contain(PluginIntegration.AuditLogFailedIssueId));

		// Unblock audit directory and run again; issue should clear automatically.
		File.Delete(blockingAuditFile);

		var succeededOutcome = await harness.Actions.ExecuteAsync(
			"create-pre-change-snapshot",
			new Dictionary<string, object?> { ["reason"] = "audit-recovered" });

		Assert.That(succeededOutcome.Succeeded, Is.True);
		var issuesAfterSuccess = (await harness.Issues.GetIssuesAsync()).DataAs<IssueListResult>()!.Issues;
		Assert.That(issuesAfterSuccess.Select(static i => i.Id), Does.Not.Contain(PluginIntegration.AuditLogFailedIssueId));
	}

	private static void CopyDirectory(string sourceDir, string destinationDir)
	{
		Directory.CreateDirectory(destinationDir);
		foreach (var file in Directory.EnumerateFiles(sourceDir))
		{
			File.Copy(file, Path.Combine(destinationDir, Path.GetFileName(file)), overwrite: true);
		}

		foreach (var directory in Directory.EnumerateDirectories(sourceDir))
		{
			CopyDirectory(directory, Path.Combine(destinationDir, Path.GetFileName(directory)));
		}
	}
}

[TestFixture]
public sealed class LocalizationTests
{
	[Test]
	public void The_catalog_is_scoped_to_the_plugin_id()
	{
		Assert.That(Strings.LocalizationCatalog.Scope, Is.EqualTo("plugin:com.willianquintino.deck-sync-vault"));
	}

	[Test]
	public void English_is_the_default_culture()
	{
		Assert.That(Strings.LocalizationCatalog.DefaultCulture, Is.EqualTo("en"));
		Assert.That(Strings.LocalizationCatalog.Cultures, Does.Contain("en"));
	}

	[Test]
	public void The_action_strings_come_from_the_catalog()
	{
		Assert.That(Strings.LocalizationCatalog.KeysOf("en"), Does.Contain("Actions.CreateSnapshot.Name"));
		Assert.That(Strings.LocalizationCatalog.KeysOf("en"), Does.Contain("Actions.ApplyTestButton.Name"));
	}

	[Test]
	public void Every_key_the_default_culture_declares_resolves_to_text()
	{
		var keys = Strings.LocalizationCatalog.KeysOf("en").ToArray();
		Assert.That(keys, Is.Not.Empty);

		foreach (var key in keys)
		{
			Assert.That(Strings.LocalizationCatalog.TryGetTemplate("en", key, out var text), Is.True);
			Assert.That(text, Is.Not.Empty);
		}
	}
}
