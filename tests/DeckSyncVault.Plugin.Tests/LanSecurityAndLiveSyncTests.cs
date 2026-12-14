using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using DeckSyncVault.Plugin.HostStorage;
using DeckSyncVault.Plugin.Integration;
using DeckSyncVault.Plugin.LanSync;
using DeckSyncVault.Plugin.Snapshots;
using MacroDeck.Plugin.Testing;
using MacroDeck.Sdk.Actions;
using MacroDeck.Sdk.ConfigFlow;
using MacroDeck.Sdk.Http;
using MacroDeck.Sdk.Notifications;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NUnit.Framework;
using Serilog;

namespace DeckSyncVault.Plugin.Tests;

[TestFixture]
public sealed class LanSecurityAndLiveSyncTests
{
	[Test]
	public async Task Lan_peer_config_flow_never_auto_preselects_discovered_peer_and_supports_blocking()
	{
		using var identity = PeerIdentityStore.CreateEphemeral("windows-main");
		var creds = new LanPeerCredentials();
		var policy = LanSecurityPolicyStore.CreateInMemory();
		var discovery = new LanPeerDiscoveryService(
			identity,
			Options.Create(new LanSyncOptions { DiscoveryPort = 0 }),
			TimeProvider.System,
			Log.Logger,
			policy);

		var strangerFp = new string('C', 64);
		discovery.RegisterDiscoveredPeer(new DiscoveredLanPeer(
			"stranger-laptop",
			strangerFp,
			"192.168.15.99",
			47831,
			"osx-arm64",
			DateTimeOffset.UtcNow));

		var flow = new LanPeerConfigFlow(identity, creds, discovery, policy);
		var ctx = new FakeConfigFlowContext();

		var start = await flow.StartAsync(ctx, CancellationToken.None);
		var discoveredField = start.NextStep!.Fields.Single(f => f.Name == LanPeerConfigFlow.DiscoveredPeerField);
		Assert.That(discoveredField.DefaultValue, Is.EqualTo(LanPeerConfigFlow.NoPeerSelection));

		var accidentalSubmit = await flow.SubmitAsync(
			LanPeerConfigFlow.StepId,
			new Dictionary<string, object?>
			{
				[LanPeerConfigFlow.DiscoveredPeerField] = LanPeerConfigFlow.NoPeerSelection,
				[LanPeerConfigFlow.PeerDecisionField] = LanPeerConfigFlow.DecisionPair,
				[LanPeerConfigFlow.PeerIdField] = "",
				[LanPeerConfigFlow.PinnedFingerprintField] = "",
			},
			ctx,
			CancellationToken.None);
		Assert.That(accidentalSubmit.Kind, Is.EqualTo(ConfigFlowResultKind.Error));

		var blockSubmit = await flow.SubmitAsync(
			LanPeerConfigFlow.StepId,
			new Dictionary<string, object?>
			{
				[LanPeerConfigFlow.DiscoveredPeerField] = strangerFp,
				[LanPeerConfigFlow.PeerDecisionField] = LanPeerConfigFlow.DecisionBlock,
			},
			ctx,
			CancellationToken.None);

		Assert.Multiple(() =>
		{
			Assert.That(blockSubmit.Kind, Is.EqualTo(ConfigFlowResultKind.Error));
			Assert.That(policy.IsBlocked(strangerFp), Is.True);
			Assert.That(discovery.GetDiscoveredPeers(), Is.Empty);
		});

		var blockedPairAttempt = await flow.SubmitAsync(
			LanPeerConfigFlow.StepId,
			new Dictionary<string, object?>
			{
				[LanPeerConfigFlow.DiscoveredPeerField] = LanPeerConfigFlow.ManualPeerSelection,
				[LanPeerConfigFlow.PeerDecisionField] = LanPeerConfigFlow.DecisionPair,
				[LanPeerConfigFlow.PeerIdField] = "stranger-laptop",
				[LanPeerConfigFlow.PeerEndpointField] = "192.168.15.99:47831",
				[LanPeerConfigFlow.PinnedFingerprintField] = strangerFp,
			},
			ctx,
			CancellationToken.None);
		Assert.That(blockedPairAttempt.Kind, Is.EqualTo(ConfigFlowResultKind.Error));
	}

	[Test]
	public async Task Blocked_peer_is_rejected_by_mtls_channel_even_if_previously_pinned_and_policy_persists()
	{
		using var fixture = new MacroDeckFixtureBuilder().WithStandardDeck();
		var resolver = new HostPathResolver(
			Options.Create(new HostStorageOptions { PluginDataDirectoryOverride = fixture.PluginDataDirectory }),
			Options.Create(new MacroDeck.Plugin.Hosting.PluginHostOptions()));

		var policy = new LanSecurityPolicyStore(resolver, TimeProvider.System);
		using var serverId = PeerIdentityStore.CreateEphemeral("peer-server");
		using var clientId = PeerIdentityStore.CreateEphemeral("peer-client");

		var serverCreds = new LanPeerCredentials();
		serverCreds.Update(new LanPeerConfigSnapshot(Guid.NewGuid(), clientId.PeerId, "127.0.0.1", 47831, clientId.CertificateSha256Fingerprint, serverId.PeerId));

		var tlsOpts = Options.Create(new LanSyncOptions { ListenAddress = IPAddress.Loopback, ListenPort = 0 });
		using var serverChan = new LanPeerTlsChannel(serverId, serverCreds, tlsOpts, Log.Logger, policy);
		serverChan.StartListener((msg, _) => Task.FromResult(msg));

		try
		{
			var clientCreds = new LanPeerCredentials();
			clientCreds.Update(new LanPeerConfigSnapshot(Guid.NewGuid(), serverId.PeerId, "127.0.0.1", serverChan.BoundPort, serverId.CertificateSha256Fingerprint, clientId.PeerId));
			using var clientChan = new LanPeerTlsChannel(clientId, clientCreds, tlsOpts, Log.Logger);

			policy.BlockPeer(clientId.CertificateSha256Fingerprint, clientId.PeerId);
			policy.SetDiscoveryEnabled(false);

			var ping = new LanSyncMessage(LanSyncMessage.CurrentProtocolVersion, LanSyncMessage.TypePing, "blk-1", clientId.PeerId, "win-x64");
			var ex = Assert.ThrowsAsync<LanPeerTransportException>(() => clientChan.SendAsync(ping));
			Assert.That(ex!.ErrorCode, Is.EqualTo("peer-auth-failed"));

			var reloaded = new LanSecurityPolicyStore(resolver, TimeProvider.System);
			Assert.Multiple(() =>
			{
				Assert.That(reloaded.DiscoveryEnabled, Is.False);
				Assert.That(reloaded.IsBlocked(clientId.CertificateSha256Fingerprint), Is.True);
			});

			Assert.That(policy.UnblockPeer(clientId.CertificateSha256Fingerprint), Is.True);
			var pong = await clientChan.SendAsync(ping);
			Assert.That(pong.AckStatus, Is.EqualTo("ok"));
		}
		finally
		{
			await serverChan.StopListenerAsync();
		}
	}

	[Test]
	public async Task Bidirectional_lan_sync_merges_additive_profiles_from_both_pcs_automatically_with_zero_prompts()
	{
		using var fixtureWin = new MacroDeckFixtureBuilder().WithStandardDeck();
		using var fixtureMac = new MacroDeckFixtureBuilder().WithStandardDeck();

		// Windows has a Windows-only profile; Mac has a Mac-only profile (pure Bucket A additive!).
		fixtureWin.McpServer.UpsertProfile("win-only-profile", "Windows Panel", 3, 5);
		fixtureMac.McpServer.UpsertProfile("mac-only-profile", "Mac Panel", 3, 5);

		await using var harnessWin = CreateHarness(fixtureWin, "DESKTOP-WIN");
		await using var harnessMac = CreateHarness(fixtureMac, "MacBook-Air");
		await harnessWin.InitializeIntegrationsAsync();
		await harnessMac.InitializeIntegrationsAsync();

		var idWin = harnessWin.Services.GetRequiredService<PeerIdentityStore>();
		var idMac = harnessMac.Services.GetRequiredService<PeerIdentityStore>();
		var chanMac = harnessMac.Services.GetRequiredService<LanPeerTlsChannel>();
		var coordWin = harnessWin.Services.GetRequiredService<LanSyncCoordinator>();
		var coordMac = harnessMac.Services.GetRequiredService<LanSyncCoordinator>();

		chanMac.StartListener(coordMac.HandleIncomingBatchAsync);

		try
		{
			harnessWin.Services.GetRequiredService<LanPeerCredentials>().Update(new LanPeerConfigSnapshot(
				Guid.NewGuid(), idMac.PeerId, "127.0.0.1", chanMac.BoundPort, idMac.CertificateSha256Fingerprint, idWin.PeerId));
			harnessMac.Services.GetRequiredService<LanPeerCredentials>().Update(new LanPeerConfigSnapshot(
				Guid.NewGuid(), idWin.PeerId, "127.0.0.1", 47831, idWin.CertificateSha256Fingerprint, idMac.PeerId));

			var outcome = await coordWin.PushSyncToAllPeersAsync();

			Assert.Multiple(() =>
			{
				Assert.That(outcome.ConflictCount, Is.EqualTo(0));
				Assert.That(outcome.AppliedCount, Is.GreaterThanOrEqualTo(1));
				Assert.That(outcome.PulledCount, Is.GreaterThanOrEqualTo(1));
				Assert.That(fixtureMac.McpServer.GetProfiles().Any(p => p["name"]?.GetValue<string>() == "Windows Panel"), Is.True);
				Assert.That(fixtureWin.McpServer.GetProfiles().Any(p => p["name"]?.GetValue<string>() == "Mac Panel"), Is.True);
				// ZERO destructive dialogs opened on either side!
				Assert.That(harnessMac.Context.NotificationService.Shown.Any(n => n.Options.Popup == NotificationPopup.Dialog), Is.False);
				Assert.That(harnessWin.Context.NotificationService.Shown.Any(n => n.Options.Popup == NotificationPopup.Dialog), Is.False);
			});
		}
		finally
		{
			await chanMac.StopListenerAsync();
		}
	}

	[Test]
	public async Task Destructive_incoming_lan_changes_prompt_dialog_and_apply_only_when_user_clicks_apply()
	{
		using var fixtureWin = new MacroDeckFixtureBuilder().WithStandardDeck();
		using var fixtureMac = new MacroDeckFixtureBuilder().WithStandardDeck();

		await using var harnessWin = CreateHarness(fixtureWin, "DESKTOP-WIN");
		await using var harnessMac = CreateHarness(fixtureMac, "MacBook-Air");
		await harnessWin.InitializeIntegrationsAsync();
		await harnessMac.InitializeIntegrationsAsync();

		var idWin = harnessWin.Services.GetRequiredService<PeerIdentityStore>();
		var idMac = harnessMac.Services.GetRequiredService<PeerIdentityStore>();
		var chanMac = harnessMac.Services.GetRequiredService<LanPeerTlsChannel>();
		var coordWin = harnessWin.Services.GetRequiredService<LanSyncCoordinator>();
		var coordMac = harnessMac.Services.GetRequiredService<LanSyncCoordinator>();

		chanMac.StartListener(coordMac.HandleIncomingBatchAsync);

		try
		{
			harnessWin.Services.GetRequiredService<LanPeerCredentials>().Update(new LanPeerConfigSnapshot(
				Guid.NewGuid(), idMac.PeerId, "127.0.0.1", chanMac.BoundPort, idMac.CertificateSha256Fingerprint, idWin.PeerId));
			harnessMac.Services.GetRequiredService<LanPeerCredentials>().Update(new LanPeerConfigSnapshot(
				Guid.NewGuid(), idWin.PeerId, "127.0.0.1", 47831, idWin.CertificateSha256Fingerprint, idMac.PeerId));

			// Establish baseline.
			await coordWin.PushSyncToAllPeersAsync();

			// Windows makes a Bucket B sensitive change (new script) + Bucket B destructive update (existing widget) + Bucket A additive variable!
			fixtureWin.McpServer.UpsertVariable("var-safe-add", "safe_additive", JsonValue.Create("hello"));
			fixtureWin.McpServer.UpsertWidget("widget-home-1", "folder-root", "ActionButton", 0, 0, new JsonObject { ["label"] = "Overwritten Label" });
			fixtureWin.McpServer.UpsertScript("new-win-script", "New Win Script", description: "Sensitive script");

			// Push runs async while we answer Mac's confirmation dialog with "apply"!
			var pushTask = coordWin.PushSyncToAllPeersAsync();
			Assert.That(await WaitUntilAsync(() => harnessMac.Context.NotificationService.Open.Count == 1, TimeSpan.FromSeconds(5)), Is.True);

			var dialog = harnessMac.Context.NotificationService.Open.Single();
			Assert.Multiple(() =>
			{
				Assert.That(dialog.Options.Popup, Is.EqualTo(NotificationPopup.Dialog));
				Assert.That(dialog.Options.Severity, Is.EqualTo(NotificationSeverity.Warning));
				Assert.That(dialog.Options.Target, Is.EqualTo(NotificationTarget.AdminUi));
				Assert.That(dialog.Options.Actions.Single(a => a.Id == PluginIntegration.DestructiveConfirmActionApply).Style, Is.EqualTo(NotificationActionStyle.Danger));
				Assert.That(dialog.Options.Actions.Any(a => a.Id == PluginIntegration.DestructiveConfirmActionKeep), Is.True);
			});

			dialog.Respond(PluginIntegration.DestructiveConfirmActionApply);
			var outcome = await pushTask;

			Assert.Multiple(() =>
			{
				Assert.That(outcome.ConflictCount, Is.EqualTo(0));
				Assert.That(fixtureMac.McpServer.GetGlobalVariables().Any(v => v["name"]?.GetValue<string>() == "safe_additive"), Is.True);
				Assert.That(fixtureMac.McpServer.GetWidgets().Single(w => w["id"]?.GetValue<string>() == "widget-home-1")["data"]?["label"]?.GetValue<string>(), Is.EqualTo("Overwritten Label"));
				Assert.That(fixtureMac.McpServer.GetScripts().Any(s => s["name"]?.GetValue<string>() == "New Win Script"), Is.True);
			});
		}
		finally
		{
			await chanMac.StopListenerAsync();
		}
	}

	[Test]
	public async Task Declining_destructive_confirmation_still_applies_additive_changes_and_quarantines_destructive_items()
	{
		using var fixtureWin = new MacroDeckFixtureBuilder().WithStandardDeck();
		using var fixtureMac = new MacroDeckFixtureBuilder().WithStandardDeck();

		await using var harnessWin = CreateHarness(fixtureWin, "DESKTOP-WIN");
		await using var harnessMac = CreateHarness(fixtureMac, "MacBook-Air");
		await harnessWin.InitializeIntegrationsAsync();
		await harnessMac.InitializeIntegrationsAsync();

		var idWin = harnessWin.Services.GetRequiredService<PeerIdentityStore>();
		var idMac = harnessMac.Services.GetRequiredService<PeerIdentityStore>();
		var chanMac = harnessMac.Services.GetRequiredService<LanPeerTlsChannel>();
		var coordWin = harnessWin.Services.GetRequiredService<LanSyncCoordinator>();
		var coordMac = harnessMac.Services.GetRequiredService<LanSyncCoordinator>();

		chanMac.StartListener(coordMac.HandleIncomingBatchAsync);

		try
		{
			harnessWin.Services.GetRequiredService<LanPeerCredentials>().Update(new LanPeerConfigSnapshot(
				Guid.NewGuid(), idMac.PeerId, "127.0.0.1", chanMac.BoundPort, idMac.CertificateSha256Fingerprint, idWin.PeerId));
			harnessMac.Services.GetRequiredService<LanPeerCredentials>().Update(new LanPeerConfigSnapshot(
				Guid.NewGuid(), idWin.PeerId, "127.0.0.1", 47831, idWin.CertificateSha256Fingerprint, idMac.PeerId));

			await coordWin.PushSyncToAllPeersAsync();

			// Mix of Bucket A (new variable) + Bucket B (updated existing widget + new automation + deleted script).
			fixtureWin.McpServer.UpsertVariable("var-safe-add", "safe_additive", JsonValue.Create("auto-ok"));
			fixtureWin.McpServer.UpsertWidget("widget-home-1", "folder-root", "ActionButton", 0, 0, new JsonObject { ["label"] = "Should Stay Quarantined" });
			fixtureWin.McpServer.UpsertAutomation("new-auto", "Dangerous Auto", enabled: true);
			fixtureWin.McpServer.RemoveScript("toggle-mic");

			var pushTask = coordWin.PushSyncToAllPeersAsync();
			Assert.That(await WaitUntilAsync(() => harnessMac.Context.NotificationService.Open.Count == 1, TimeSpan.FromSeconds(5)), Is.True);

			// User clicks "keep" -> Bucket A MUST be applied, Bucket B MUST NOT be applied and MUST be quarantined!
			harnessMac.Context.NotificationService.Open.Single().Respond(PluginIntegration.DestructiveConfirmActionKeep);
			var outcome = await pushTask;

			var conflictsOnMac = await harnessMac.Services.GetRequiredService<SyncConflictStore>().ListOpenConflictsAsync();

			Assert.Multiple(() =>
			{
				Assert.That(outcome.ConflictCount, Is.EqualTo(3));
				// Bucket A applied automatically!
				Assert.That(fixtureMac.McpServer.GetGlobalVariables().Any(v => v["name"]?.GetValue<string>() == "safe_additive"), Is.True);
				// Bucket B NOT applied!
				Assert.That(fixtureMac.McpServer.GetWidgets().Single(w => w["id"]?.GetValue<string>() == "widget-home-1")["data"]?["label"]?.GetValue<string>(), Is.EqualTo("Home Button"));
				Assert.That(fixtureMac.McpServer.GetAutomations().Any(a => a["name"]?.GetValue<string>() == "Dangerous Auto"), Is.False);
				Assert.That(fixtureMac.McpServer.GetScripts().Any(s => s["id"]?.GetValue<string>() == "toggle-mic"), Is.True);
				// Quarantined in SyncConflictStore for explicit user approval later!
				Assert.That(conflictsOnMac, Has.Count.EqualTo(3));
			});

			// Now user explicitly approves all quarantined items via ResolveSyncConflictAction -> TakeRemote!
			var resolveRes = await harnessMac.Actions.ExecuteAsync(
				ResolveSyncConflictAction.ActionId,
				new Dictionary<string, object?>
				{
					[ResolveSyncConflictAction.ConflictIdParameter] = ResolveSyncConflictAction.AllConflictsValue,
					[ResolveSyncConflictAction.ResolutionParameter] = ResolveSyncConflictAction.ChoiceTakeRemote,
				});

			Assert.Multiple(async () =>
			{
				Assert.That(resolveRes.Succeeded, Is.True);
				Assert.That(await harnessMac.Services.GetRequiredService<SyncConflictStore>().ListOpenConflictsAsync(), Is.Empty);
				Assert.That(fixtureMac.McpServer.GetWidgets().Single(w => w["id"]?.GetValue<string>() == "widget-home-1")["data"]?["label"]?.GetValue<string>(), Is.EqualTo("Should Stay Quarantined"));
				Assert.That(fixtureMac.McpServer.GetAutomations().Any(a => a["name"]?.GetValue<string>() == "Dangerous Auto"), Is.True);
				Assert.That(fixtureMac.McpServer.GetScripts().Any(s => s["id"]?.GetValue<string>() == "toggle-mic"), Is.False);
			});
		}
		finally
		{
			await chanMac.StopListenerAsync();
		}
	}

	[Test]
	public async Task Initiator_bidirectional_pullback_prompts_confirmation_on_destructive_changes_from_peer_ack()
	{
		using var fixtureWin = new MacroDeckFixtureBuilder().WithStandardDeck();
		using var fixtureMac = new MacroDeckFixtureBuilder().WithStandardDeck();

		await using var harnessWin = CreateHarness(fixtureWin, "DESKTOP-WIN");
		await using var harnessMac = CreateHarness(fixtureMac, "MacBook-Air");
		await harnessWin.InitializeIntegrationsAsync();
		await harnessMac.InitializeIntegrationsAsync();

		var idWin = harnessWin.Services.GetRequiredService<PeerIdentityStore>();
		var idMac = harnessMac.Services.GetRequiredService<PeerIdentityStore>();
		var chanMac = harnessMac.Services.GetRequiredService<LanPeerTlsChannel>();
		var coordWin = harnessWin.Services.GetRequiredService<LanSyncCoordinator>();
		var coordMac = harnessMac.Services.GetRequiredService<LanSyncCoordinator>();
		chanMac.StartListener(coordMac.HandleIncomingBatchAsync);

		try
		{
			harnessWin.Services.GetRequiredService<LanPeerCredentials>().Update(new LanPeerConfigSnapshot(
				Guid.NewGuid(), idMac.PeerId, "127.0.0.1", chanMac.BoundPort, idMac.CertificateSha256Fingerprint, idWin.PeerId));
			harnessMac.Services.GetRequiredService<LanPeerCredentials>().Update(new LanPeerConfigSnapshot(
				Guid.NewGuid(), idWin.PeerId, "127.0.0.1", 47831, idWin.CertificateSha256Fingerprint, idMac.PeerId));

			// Establish baseline.
			await coordWin.PushSyncToAllPeersAsync();

			// Peer Win makes a benign additive change while Peer Mac adds a script (Bucket B).
			// Peer Mac applies Win's variable automatically and returns its snapshot in the ACK;
			// Peer Win's pull-back MUST prompt the user on Peer Win before applying Mac's script!
			fixtureWin.McpServer.UpsertVariable("var-win-ping", "win_ping", JsonValue.Create("1"));
			fixtureMac.McpServer.UpsertScript("mac-only-script", "Mac Script", description: "from-mac");

			var pushTask = coordWin.PushSyncToAllPeersAsync();
			Assert.That(await WaitUntilAsync(() => harnessWin.Context.NotificationService.Open.Count == 1, TimeSpan.FromSeconds(5)), Is.True);

			var dialog = harnessWin.Context.NotificationService.Open.Single();
			Assert.That(dialog.Options.Popup, Is.EqualTo(NotificationPopup.Dialog));
			Assert.That(dialog.Options.Severity, Is.EqualTo(NotificationSeverity.Warning));

			// Decline on initiator -> script NOT applied on Peer Win and quarantined in Peer Win's SyncConflictStore!
			dialog.Respond(PluginIntegration.DestructiveConfirmActionKeep);
			var outcome = await pushTask;

			var conflictsOnWin = await harnessWin.Services.GetRequiredService<SyncConflictStore>().ListOpenConflictsAsync();
			Assert.Multiple(() =>
			{
				Assert.That(outcome.ConflictCount, Is.EqualTo(1));
				Assert.That(fixtureWin.McpServer.GetScripts().Any(s => s["id"]?.GetValue<string>() == "mac-only-script"), Is.False);
				Assert.That(conflictsOnWin, Has.Count.EqualTo(1));
				Assert.That(conflictsOnWin[0].RelativePathUnderData, Is.EqualTo("scripts/mac-only-script.json"));
			});
		}
		finally
		{
			await chanMac.StopListenerAsync();
		}
	}

	[Test]
	public async Task Local_mcp_plan_merge_places_new_widget_in_free_slot_as_additive_and_enforces_loopback()
	{
		Assert.Multiple(() =>
		{
			Assert.That(LocalMcpCredentials.TryParseLoopbackEndpoint("http://192.168.15.10:8193/mcp", out _), Is.False);
			Assert.That(LocalMcpCredentials.TryParseLoopbackEndpoint("https://evil.example.com/mcp", out _), Is.False);
			Assert.That(LocalMcpCredentials.TryParseLoopbackEndpoint("http://127.0.0.1:8193/mcp", out var okUri), Is.True);
			Assert.That(okUri.AbsolutePath, Is.EqualTo("/mcp"));
		});

		using var server = new FakeMacroDeckMcpServer().WithStandardDeck();
		var factory = new RoutingHttpClientFactory(server);
		var creds = new LocalMcpCredentials();
		creds.Update(FakeMacroDeckMcpServer.CreateDefaultCredentials());
		var applier = new LiveMcpDeckApplier(factory, creds, Log.Logger);

		// Incoming Windows profile named "Perfil padrão" with a new widget at (0,0), while local "Default Profile" ALREADY has "widget-home-1" at (0,0).
		var remoteProfileJson = """
		{
		  "id": "win-other-id",
		  "name": "Perfil padrão",
		  "defaultRows": 3,
		  "defaultColumns": 5,
		  "folders": [
		    {
		      "id": "win-home-id",
		      "name": "Home",
		      "parentId": null,
		      "isDefault": true,
		      "widgets": [
		        {
		          "id": "win-widget-new",
		          "type": "ActionButton",
		          "positionX": 0,
		          "positionY": 0,
		          "width": 1,
		          "height": 1,
		          "data": {"label":"Incoming Button"}
		        }
		      ]
		    }
		  ]
		}
		""";

		var bytes = Encoding.UTF8.GetBytes(remoteProfileJson);
		var item = new CanonicalSnapshotItem("profiles/win-other-id.json", bytes, "sha", bytes.Length);

		var plan = await applier.PlanMergeAsync([item]);
		Assert.Multiple(() =>
		{
			Assert.That(plan.HasAdditiveChanges, Is.True);
			Assert.That(plan.HasDestructiveChanges, Is.False);
			Assert.That(plan.AdditiveChanges, Has.Count.EqualTo(1));
			Assert.That(plan.AdditiveChanges[0]["op"]!.GetValue<string>(), Is.EqualTo("create"));
			Assert.That(plan.AdditiveChanges[0]["entity"]!.GetValue<string>(), Is.EqualTo("widget"));
			Assert.That(plan.AdditiveChanges[0]["data"]!["folderId"]!.GetValue<string>(), Is.EqualTo("folder-root"));
			Assert.That(plan.AdditiveChanges[0]["data"]!["positionX"]!.GetValue<int>(), Is.EqualTo(1));
			Assert.That(plan.AdditiveChanges[0]["data"]!["positionY"]!.GetValue<int>(), Is.EqualTo(0));
		});
	}

	[Test]
	public async Task Batch_conflict_resolution_and_dynamic_peer_options_work_cleanly()
	{
		using var fixture = new MacroDeckFixtureBuilder().WithStandardDeck();
		await using var harness = CreateHarness(fixture, "DESKTOP-WIN");
		await harness.InitializeIntegrationsAsync();

		var creds = harness.Services.GetRequiredService<LanPeerCredentials>();
		creds.AddOrUpdate(new LanPeerConfigSnapshot(Guid.NewGuid(), "MacBook-Air", "auto", 47831, new string('A', 64), "DESKTOP-WIN"));
		creds.AddOrUpdate(new LanPeerConfigSnapshot(Guid.NewGuid(), "Linux-Box", "192.168.15.30", 47831, new string('B', 64), "DESKTOP-WIN"));

		var integration = harness.Services.GetRequiredService<PluginIntegration>();
		var syncAction = integration.Actions.OfType<SyncWithLanPeerAction>().Single();
		var peerOptions = await syncAction.GetDynamicOptionsAsync(
			new DynamicOptionsContext
			{
				ParameterName = SyncWithLanPeerAction.PeerIdParameter,
				CurrentParameters = new Dictionary<string, object?>(),
			},
			CancellationToken.None);
		Assert.Multiple(() =>
		{
			Assert.That(peerOptions.Options.Any(o => o.Value == "MacBook-Air"), Is.True);
			Assert.That(peerOptions.Options.Any(o => o.Value == "Linux-Box"), Is.True);
			Assert.That(peerOptions.Options.Any(o => o.Value == SyncWithLanPeerAction.AllPairedPeersValue), Is.True);
		});

		var conflictStore = harness.Services.GetRequiredService<SyncConflictStore>();
		var bytes1 = Encoding.UTF8.GetBytes("""{"id":"one","name":"Script One","flows":[]}""");
		var bytes2 = Encoding.UTF8.GetBytes("""{"id":"two","name":"Script Two","flows":[]}""");
		await conflictStore.SaveConflictAsync(new SyncConflictItem("c-1", "scripts/one.json", DateTimeOffset.UtcNow, "DESKTOP-WIN", "MacBook-Air", null, "l1", Encoding.UTF8.GetBytes("{}"), "r1", bytes1));
		await conflictStore.SaveConflictAsync(new SyncConflictItem("c-2", "scripts/two.json", DateTimeOffset.UtcNow, "DESKTOP-WIN", "MacBook-Air", null, "l2", Encoding.UTF8.GetBytes("{}"), "r2", bytes2));

		var resolveAction = integration.Actions.OfType<ResolveSyncConflictAction>().Single();
		var conflictOptions = await resolveAction.GetDynamicOptionsAsync(
			new DynamicOptionsContext
			{
				ParameterName = ResolveSyncConflictAction.ConflictIdParameter,
				CurrentParameters = new Dictionary<string, object?>(),
			},
			CancellationToken.None);
		Assert.That(conflictOptions.Options.Any(o => o.Value == ResolveSyncConflictAction.AllConflictsValue), Is.True);

		var batchRes = await harness.Actions.ExecuteAsync(
			ResolveSyncConflictAction.ActionId,
			new Dictionary<string, object?>
			{
				[ResolveSyncConflictAction.ConflictIdParameter] = ResolveSyncConflictAction.AllConflictsValue,
				[ResolveSyncConflictAction.ResolutionParameter] = ResolveSyncConflictAction.ChoiceTakeRemote,
			});

		Assert.Multiple(async () =>
		{
			Assert.That(batchRes.Succeeded, Is.True);
			Assert.That(await conflictStore.ListOpenConflictsAsync(), Is.Empty);
			Assert.That(fixture.McpServer.GetScripts().Any(s => s["name"]?.GetValue<string>() == "Script One"), Is.True);
			Assert.That(fixture.McpServer.GetScripts().Any(s => s["name"]?.GetValue<string>() == "Script Two"), Is.True);
		});
	}

	[Test]
	public async Task Realtime_watcher_syncs_via_WidgetsChanged_and_api_fingerprint_polling_without_FileSystemWatcher()
	{
		using var fixtureWin = new MacroDeckFixtureBuilder().WithStandardDeck();
		using var fixtureMac = new MacroDeckFixtureBuilder().WithStandardDeck();

		await using var harnessWin = CreateHarness(fixtureWin, "DESKTOP-WIN", debounceMs: 100, pollMs: 80);
		await using var harnessMac = CreateHarness(fixtureMac, "MacBook-Air", debounceMs: 100, pollMs: 80);
		await harnessWin.InitializeIntegrationsAsync();
		await harnessMac.InitializeIntegrationsAsync();

		var idWin = harnessWin.Services.GetRequiredService<PeerIdentityStore>();
		var idMac = harnessMac.Services.GetRequiredService<PeerIdentityStore>();
		var chanWin = harnessWin.Services.GetRequiredService<LanPeerTlsChannel>();
		var chanMac = harnessMac.Services.GetRequiredService<LanPeerTlsChannel>();
		var coordWin = harnessWin.Services.GetRequiredService<LanSyncCoordinator>();
		var coordMac = harnessMac.Services.GetRequiredService<LanSyncCoordinator>();
		var watcherWin = harnessWin.Services.GetRequiredService<LanRealtimeSyncWatcher>();
		var watcherMac = harnessMac.Services.GetRequiredService<LanRealtimeSyncWatcher>();

		coordWin.BeginRemoteApplySuppression = watcherWin.BeginRemoteApplySuppression;
		coordMac.BeginRemoteApplySuppression = watcherMac.BeginRemoteApplySuppression;

		chanWin.StartListener(coordWin.HandleIncomingBatchAsync);
		chanMac.StartListener(coordMac.HandleIncomingBatchAsync);

		try
		{
			harnessWin.Services.GetRequiredService<LanPeerCredentials>().Update(new LanPeerConfigSnapshot(
				Guid.NewGuid(), idMac.PeerId, "127.0.0.1", chanMac.BoundPort, idMac.CertificateSha256Fingerprint, idWin.PeerId));
			harnessMac.Services.GetRequiredService<LanPeerCredentials>().Update(new LanPeerConfigSnapshot(
				Guid.NewGuid(), idWin.PeerId, "127.0.0.1", chanWin.BoundPort, idWin.CertificateSha256Fingerprint, idMac.PeerId));

			await coordWin.PushSyncToAllPeersAsync();

			watcherWin.Start();
			watcherMac.Start();

			// 1. Add a widget on Windows and raise host WidgetsChanged event -> arrives automatically on Mac!
			fixtureWin.McpServer.UpsertWidget("w-realtime-1", "folder-root", "ActionButton", 3, 0, new JsonObject { ["label"] = "Live Event Button" });
			harnessWin.Context.Widgets.RaiseWidgetsChanged();

			Assert.That(
				await WaitUntilAsync(
					() => fixtureMac.McpServer.GetWidgets().Any(w => w["data"]?["label"]?.GetValue<string>() == "Live Event Button"),
					TimeSpan.FromSeconds(5)),
				Is.True);

			// 2. Add a global variable on Mac WITHOUT raising WidgetsChanged -> background fingerprint poller detects and syncs to Windows!
			await Task.Delay(300);
			fixtureMac.McpServer.UpsertVariable("var-mac-poll", "mac_polled_var", JsonValue.Create("from-mac"));

			Assert.That(
				await WaitUntilAsync(
					() => fixtureWin.McpServer.GetGlobalVariables().Any(v => v["name"]?.GetValue<string>() == "mac_polled_var"),
					TimeSpan.FromSeconds(5)),
				Is.True);
		}
		finally
		{
			watcherWin.Stop();
			watcherMac.Stop();
			await chanWin.StopListenerAsync();
			await chanMac.StopListenerAsync();
		}
	}

	private static async Task<bool> WaitUntilAsync(Func<bool> predicate, TimeSpan timeout)
	{
		var deadline = DateTimeOffset.UtcNow + timeout;
		while (DateTimeOffset.UtcNow < deadline)
		{
			if (predicate())
			{
				return true;
			}

			await Task.Delay(50);
		}

		return predicate();
	}

	private static PluginTestHarness CreateHarness(
		MacroDeckFixtureBuilder fixture,
		string peerId,
		int debounceMs = 1500,
		int pollMs = 5000)
	{
		var harness = PluginTestHarness.Create(builder =>
		{
			builder
				.UseLocalization(Strings.LocalizationCatalog)
				.RegisterIntegration<PluginIntegration>();

			builder.Services.AddDeckSyncVaultHostStorage(
				opts =>
				{
					opts.PluginDataDirectoryOverride = fixture.PluginDataDirectory;
				},
				configureLanSync: lan =>
				{
					lan.ListenAddress = IPAddress.Loopback;
					lan.ListenPort = 0;
					lan.AutoStartListener = false;
					lan.EnableDiscovery = false;
					lan.EnableRealtimeAutoSync = false;
					lan.RealtimeDebounceDelay = TimeSpan.FromMilliseconds(debounceMs);
					lan.RealtimePollInterval = TimeSpan.FromMilliseconds(pollMs);
				});

			builder.Services.AddSingleton<IHttpClientFactory>(new RoutingHttpClientFactory(fixture.McpServer));
			builder.Services.AddSingleton(PeerIdentityStore.CreateEphemeral(peerId));
		});

		FakeMacroDeckMcpServer.SeedLocalApiConfig(harness);
		return harness;
	}

	private sealed class FakeConfigFlowContext : IConfigFlowContext
	{
		public IOAuthSession OAuth => throw new NotSupportedException();

		public IHostHttp Http { get; } = new FakeHttp();

		private sealed class FakeHttp : IHostHttp
		{
			public string UserAgent => "MacroDeckTestHost/3.1.2";
		}
	}
}
