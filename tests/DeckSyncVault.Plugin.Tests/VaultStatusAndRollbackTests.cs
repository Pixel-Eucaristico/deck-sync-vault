using DeckSyncVault.Plugin.Backups;
using DeckSyncVault.Plugin.HostStorage;
using DeckSyncVault.Plugin.Integration;
using DeckSyncVault.Plugin.LanSync;
using MacroDeck.Plugin.Protocol.Capabilities.Issues;
using MacroDeck.Plugin.Protocol.Capabilities.Variables;
using MacroDeck.Plugin.Testing;
using MacroDeck.Sdk.Notifications;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;

namespace DeckSyncVault.Plugin.Tests;

[TestFixture]
public sealed class VaultStatusAndRollbackTests
{
	private static readonly string SyntheticPat = string.Concat("github_pat_", new string('Z', 44));
	private static readonly string SyntheticAccessToken = string.Concat("ya29.secret_", new string('Q', 32));
	private static readonly string SyntheticRefreshToken = string.Concat("1//0refresh_", new string('W', 32));
	private const string RecoveryKey = "owner-secret-recovery-key-e05";

	[Test]
	public async Task Exposes_all_ten_secret_free_status_variables_reflecting_live_targets_snapshots_and_conflicts()
	{
		using var fixture = new MacroDeckFixtureBuilder()
			.WithStandardLayout(includeSecretsAndExcluded: true)
			.WithSupported312Migrations();

		await using var harness = CreateHarness(fixture);
		await harness.InitializeIntegrationsAsync();

		// Configure all three targets concurrently (GitHub + Google Drive + LAN Peer).
		harness.Services.GetRequiredService<GitHubBackupCredentials>().Update(new GitHubBackupConfigSnapshot(
			Guid.NewGuid(), "owner", "private-repo", "main", "snapshots", "win-kvm", SyntheticPat, RecoveryKey));
		harness.Services.GetRequiredService<GoogleDriveBackupCredentials>().Update(new GoogleDriveBackupConfigSnapshot(
			Guid.NewGuid(), "client-id-12345", "user-client-secret", SyntheticAccessToken, SyntheticRefreshToken,
			DateTimeOffset.UtcNow.AddHours(1), "Deck Vault", "win-kvm", RecoveryKey));
		harness.Services.GetRequiredService<LanPeerCredentials>().Update(new LanPeerConfigSnapshot(
			Guid.NewGuid(), "mac-studio", "192.168.1.42", 47831, new string('A', 64), "win-kvm"));

		var tracker = harness.Services.GetRequiredService<VaultStatusTracker>();
		tracker.SetOpenConflictCount(2);
		tracker.RecordBackupCompleted("github", new DateTimeOffset(2026, 12, 12, 22, 50, 0, TimeSpan.Zero));
		tracker.RecordLanSyncCompleted(142.4, "applied");

		var snapshotOutcome = await harness.Actions.ExecuteAsync("create-pre-change-snapshot");
		Assert.That(snapshotOutcome.Succeeded, Is.True);

		var allDefinitions = VaultStatusVariables.Definitions;
		Assert.That(allDefinitions, Has.Count.EqualTo(10));

		var readings = new Dictionary<string, VariableReadingDto>(StringComparer.Ordinal);
		foreach (var def in allDefinitions)
		{
			var response = await harness.Variables.GetAsync(def.Id!);
			Assert.That(response.Succeeded, Is.True, $"Variable '{def.Id}' must resolve through IVariableProvider.");
			var dto = response.DataAs<VariableReadingDto>();
			Assert.That(dto, Is.Not.Null);
			Assert.That(dto!.Value, Is.Not.Null, $"Variable '{def.Id}' must be available.");
			readings[def.Id!] = dto;

			var serialized = System.Text.Json.JsonSerializer.Serialize(dto);
			// INV-4: Zero secrets may ever surface in status variables.
			Assert.Multiple(() =>
			{
				Assert.That(serialized, Does.Not.Contain(SyntheticPat));
				Assert.That(serialized, Does.Not.Contain(SyntheticAccessToken));
				Assert.That(serialized, Does.Not.Contain(SyntheticRefreshToken));
				Assert.That(serialized, Does.Not.Contain(RecoveryKey));
			});
		}

		Assert.Multiple(() =>
		{
			Assert.That(readings[VaultStatusVariables.HostReadyId].Value!.Boolean, Is.True);
			Assert.That(readings[VaultStatusVariables.GitHubConfiguredId].Value!.Boolean, Is.True);
			Assert.That(readings[VaultStatusVariables.DriveConfiguredId].Value!.Boolean, Is.True);
			Assert.That(readings[VaultStatusVariables.LanPeerPairedId].Value!.Boolean, Is.True);
			Assert.That(readings[VaultStatusVariables.OpenConflictsId].Value!.Number, Is.EqualTo(2));
			Assert.That(readings[VaultStatusVariables.LocalSnapshotsId].Value!.Number, Is.EqualTo(1));
			Assert.That(readings[VaultStatusVariables.SuppressedLoopsId].Value!.Number, Is.EqualTo(0));
			Assert.That(readings[VaultStatusVariables.LastSyncLatencyMsId].Value!.Number, Is.EqualTo(142));
			Assert.That(readings[VaultStatusVariables.LastBackupUtcId].Value!.Text, Does.StartWith("2026-12-12T22:50:00"));
			Assert.That(readings[VaultStatusVariables.LastOperationId].Value!.Text, Is.EqualTo("lan-sync:applied"));
		});
	}

	[Test]
	public async Task One_click_rollback_restores_newest_pre_change_snapshot_preserves_local_identity_and_prompts_restart()
	{
		using var fixture = new MacroDeckFixtureBuilder()
			.WithStandardLayout(includeSecretsAndExcluded: true)
			.WithSupported312Migrations();

		var originalScript = await File.ReadAllTextAsync(Path.Combine(fixture.DataDirectory, "scripts", "toggle-mic.json"));
		var pairingsBefore = await File.ReadAllBytesAsync(Path.Combine(fixture.HostRootDirectory, "companion-app", "pairings.json"));
		var hostKeyBefore = await File.ReadAllBytesAsync(Path.Combine(fixture.HostRootDirectory, "keys", "host-identity.pem"));
		var dbBefore = await File.ReadAllBytesAsync(fixture.DatabaseFilePath);

		await using var harness = CreateHarness(fixture);
		await harness.InitializeIntegrationsAsync();

		// Capture a pre-change snapshot before modifying the deck.
		var snapOutcome = await harness.Actions.ExecuteAsync(
			"create-pre-change-snapshot",
			new Dictionary<string, object?> { ["reason"] = "Before risky edit" });
		Assert.That(snapOutcome.Succeeded, Is.True);

		// Simulate an unwanted edit + extra file.
		fixture.WriteFileUnderData("scripts/toggle-mic.json", """{"id":"toggle-mic","broken":true}""");
		fixture.WriteFileUnderData("scripts/unwanted-new-file.json", """{"removeMe":true}""");

		// Execute one-click rollback with zero parameters (automatically targets newest snapshot).
		var rollbackOutcome = await harness.Actions.ExecuteAsync(RollbackLatestSnapshotAction.ActionId);
		Assert.That(rollbackOutcome.Succeeded, Is.True);

		Assert.Multiple(() =>
		{
			Assert.That(File.ReadAllText(Path.Combine(fixture.DataDirectory, "scripts", "toggle-mic.json")), Is.EqualTo(originalScript));
			Assert.That(File.Exists(Path.Combine(fixture.DataDirectory, "scripts", "unwanted-new-file.json")), Is.False);
			Assert.That(File.ReadAllBytes(Path.Combine(fixture.HostRootDirectory, "companion-app", "pairings.json")), Is.EqualTo(pairingsBefore));
			Assert.That(File.ReadAllBytes(Path.Combine(fixture.HostRootDirectory, "keys", "host-identity.pem")), Is.EqualTo(hostKeyBefore));
			Assert.That(File.ReadAllBytes(fixture.DatabaseFilePath), Is.EqualTo(dbBefore));
		});

		// AD-3 restart confirmation + status variable updated.
		var issues = (await harness.Issues.GetIssuesAsync()).DataAs<IssueListResult>()!;
		Assert.That(issues.Issues.Any(static i => i.Id == PluginIntegration.HostRestartRequiredIssueId), Is.True);
		Assert.That(harness.Context.NotificationService.Shown.Any(static n => n.Options.Popup == NotificationPopup.Dialog), Is.True);

		var tracker = harness.Services.GetRequiredService<VaultStatusTracker>();
		Assert.That(tracker.LastOperation, Does.StartWith("rollback:"));
	}

	[Test]
	public async Task One_click_rollback_fails_cleanly_when_no_local_snapshots_exist()
	{
		using var fixture = new MacroDeckFixtureBuilder()
			.WithStandardLayout(includeSecretsAndExcluded: false)
			.WithSupported312Migrations();

		await using var harness = CreateHarness(fixture);
		await harness.InitializeIntegrationsAsync();

		var outcome = await harness.Actions.ExecuteAsync(RollbackLatestSnapshotAction.ActionId);
		Assert.That(outcome.Succeeded, Is.False);
	}

	private static PluginTestHarness CreateHarness(MacroDeckFixtureBuilder fixture) =>
		PluginTestHarness.Create(builder =>
		{
			builder
				.UseLocalization(Strings.LocalizationCatalog)
				.RegisterIntegration<PluginIntegration>();

			builder.Services.AddDeckSyncVaultHostStorage(opts =>
			{
				opts.HostDataDirectoryOverride = fixture.HostRootDirectory;
				opts.PluginDataDirectoryOverride = fixture.PluginDataDirectory;
			});
		});
}
