using System.Text.Json.Nodes;
using DeckSyncVault.Plugin.Backups;
using DeckSyncVault.Plugin.HostStorage;
using DeckSyncVault.Plugin.Integration;
using DeckSyncVault.Plugin.LanSync;
using MacroDeck.Plugin.Protocol.Capabilities.Variables;
using MacroDeck.Plugin.Testing;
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
		using var fixture = new MacroDeckFixtureBuilder().WithStandardDeck();

		await using var harness = CreateHarness(fixture);
		await harness.InitializeIntegrationsAsync();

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
		tracker.RecordLanSyncCompleted(142.4, "applied-live");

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
			Assert.That(readings[VaultStatusVariables.LastOperationId].Value!.Text, Is.EqualTo("lan-sync:applied-live"));
		});
	}

	[Test]
	public async Task One_click_rollback_uses_official_mcp_undo_when_recent_live_batch_exists()
	{
		using var fixture = new MacroDeckFixtureBuilder().WithStandardDeck();
		await using var harness = CreateHarness(fixture);
		await harness.InitializeIntegrationsAsync();

		var applier = harness.Services.GetRequiredService<LiveMcpDeckApplier>();
		var applyRes = await applier.ApplyChangeListAsync(
		[
			new JsonObject
			{
				["op"] = "create",
				["entity"] = "variable",
				["data"] = new JsonObject
				{
					["name"] = "temporary_flag",
					["scope"] = "global",
					["type"] = "string",
					["value"] = "yes",
				},
			},
		]);

		Assert.That(applyRes.BatchIds, Has.Count.EqualTo(1));
		Assert.That(fixture.McpServer.GetGlobalVariables().Any(v => v["name"]?.GetValue<string>() == "temporary_flag"), Is.True);

		var rollbackOutcome = await harness.Actions.ExecuteAsync(RollbackLatestSnapshotAction.ActionId);
		Assert.Multiple(() =>
		{
			Assert.That(rollbackOutcome.Succeeded, Is.True);
			Assert.That(fixture.McpServer.UndoCallBatchIds, Has.Count.EqualTo(1));
			Assert.That(fixture.McpServer.UndoCallBatchIds[0], Is.EqualTo(applyRes.BatchIds[0]));
			Assert.That(fixture.McpServer.GetGlobalVariables().Any(v => v["name"]?.GetValue<string>() == "temporary_flag"), Is.False);
			Assert.That(harness.Services.GetRequiredService<VaultStatusTracker>().LastOperation, Does.StartWith("rollback:"));
		});
	}

	[Test]
	public async Task One_click_rollback_restores_newest_pre_change_snapshot_live_without_restart()
	{
		using var fixture = new MacroDeckFixtureBuilder().WithStandardDeck();

		await using var harness = CreateHarness(fixture);
		await harness.InitializeIntegrationsAsync();

		var snapOutcome = await harness.Actions.ExecuteAsync(
			"create-pre-change-snapshot",
			new Dictionary<string, object?> { ["reason"] = "Before risky edit" });
		Assert.That(snapOutcome.Succeeded, Is.True);

		// Simulate an unwanted edit + extra script directly on the live Macro Deck host.
		fixture.McpServer.UpsertScript("toggle-mic", "Toggle Mic", description: "BROKEN");
		fixture.McpServer.UpsertScript("unwanted-new", "Unwanted Script", description: "remove me");

		var rollbackOutcome = await harness.Actions.ExecuteAsync(RollbackLatestSnapshotAction.ActionId);
		Assert.That(rollbackOutcome.Succeeded, Is.True);

		var scriptsAfter = fixture.McpServer.GetScripts();
		Assert.Multiple(() =>
		{
			Assert.That(scriptsAfter.Single(s => s["id"]?.GetValue<string>() == "toggle-mic")["description"]?.GetValue<string>(), Is.EqualTo("Mutes or unmutes microphone"));
			Assert.That(scriptsAfter.Any(s => s["id"]?.GetValue<string>() == "unwanted-new"), Is.False);
			Assert.That(harness.Services.GetRequiredService<VaultStatusTracker>().LastOperation, Does.StartWith("rollback:"));
		});
	}

	[Test]
	public async Task One_click_rollback_fails_cleanly_when_no_recent_batch_or_snapshots_exist()
	{
		using var fixture = new MacroDeckFixtureBuilder().WithStandardDeck();

		await using var harness = CreateHarness(fixture);
		await harness.InitializeIntegrationsAsync();

		var outcome = await harness.Actions.ExecuteAsync(RollbackLatestSnapshotAction.ActionId);
		Assert.That(outcome.Succeeded, Is.False);
	}

	private static PluginTestHarness CreateHarness(MacroDeckFixtureBuilder fixture)
	{
		var harness = PluginTestHarness.Create(builder =>
		{
			builder
				.UseLocalization(Strings.LocalizationCatalog)
				.RegisterIntegration<PluginIntegration>();

			builder.Services.AddDeckSyncVaultHostStorage(opts =>
			{
				opts.PluginDataDirectoryOverride = fixture.PluginDataDirectory;
			});

			builder.Services.AddSingleton<IHttpClientFactory>(new RoutingHttpClientFactory(fixture.McpServer));
		});

		FakeMacroDeckMcpServer.SeedLocalApiConfig(harness);
		return harness;
	}
}
