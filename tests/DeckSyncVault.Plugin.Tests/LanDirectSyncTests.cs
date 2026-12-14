using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DeckSyncVault.Plugin.HostStorage;
using DeckSyncVault.Plugin.Integration;
using DeckSyncVault.Plugin.LanSync;
using DeckSyncVault.Plugin.Snapshots;
using MacroDeck.Plugin.Protocol.Capabilities.Issues;
using MacroDeck.Plugin.Testing;
using MacroDeck.Sdk.ConfigFlow;
using MacroDeck.Sdk.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NUnit.Framework;
using Serilog.Core;

namespace DeckSyncVault.Plugin.Tests;

[TestFixture]
public sealed class LanDirectSyncTests
{
	private const string SupportedSchema = LiveMcpDeckApplier.SupportedContractVersion;
	private static readonly DateTimeOffset BaseUtc = new(2026, 12, 12, 22, 30, 0, TimeSpan.Zero);

	[Test]
	public async Task Three_way_diff_applies_remote_only_keeps_local_only_and_quarantines_two_sided_conflicts()
	{
		var commonScriptBytes = Encoding.UTF8.GetBytes("""{"v":1}""");
		var baseSnapshot = await CanonicalSnapshotPackager.BuildFromItemsAsync(
			"base-1",
			BaseUtc,
			"win-host",
			SupportedSchema,
			"win-x64",
			[
				("scripts/shared.json", commonScriptBytes),
				("scripts/remote-only.json", Encoding.UTF8.GetBytes("""{"v":1}""")),
				("scripts/local-only.json", Encoding.UTF8.GetBytes("""{"v":1}""")),
				("scripts/conflict.json", Encoding.UTF8.GetBytes("""{"v":1}""")),
			]);

		var baseline = new SyncBaselineState(
			SyncBaselineState.CurrentFormatVersion,
			BaseUtc,
			"win-host",
			baseSnapshot.Items.ToDictionary(static i => i.RelativePathUnderData, static i => i.Sha256, StringComparer.OrdinalIgnoreCase));

		var local = await CanonicalSnapshotPackager.BuildFromItemsAsync(
			"local-1",
			BaseUtc.AddMinutes(1),
			"win-host",
			SupportedSchema,
			"win-x64",
			[
				("scripts/shared.json", commonScriptBytes),
				("scripts/remote-only.json", Encoding.UTF8.GetBytes("""{"v":1}""")),
				("scripts/local-only.json", Encoding.UTF8.GetBytes("""{"v":"local-edit"}""")),
				("scripts/conflict.json", Encoding.UTF8.GetBytes("""{"v":"windows-side"}""")),
			]);

		var remote = await CanonicalSnapshotPackager.BuildFromItemsAsync(
			"remote-1",
			BaseUtc.AddMinutes(2),
			"mac-host",
			SupportedSchema,
			"osx-arm64",
			[
				("scripts/shared.json", commonScriptBytes),
				("scripts/remote-only.json", Encoding.UTF8.GetBytes("""{"v":"remote-edit"}""")),
				("scripts/local-only.json", Encoding.UTF8.GetBytes("""{"v":1}""")),
				("scripts/conflict.json", Encoding.UTF8.GetBytes("""{"v":"mac-side"}""")),
			]);

		var diff = ThreeWaySyncDiffEngine.ComputeDiff(baseline, local, remote, BaseUtc.AddMinutes(3));

		Assert.Multiple(() =>
		{
			Assert.That(diff.RemoteWritesToApply, Has.Count.EqualTo(1));
			Assert.That(diff.RemoteWritesToApply[0].RelativePathUnderData, Is.EqualTo("scripts/remote-only.json"));
			Assert.That(diff.RemoteDeletesToApply, Is.Empty);
			Assert.That(diff.Conflicts, Has.Count.EqualTo(1));
			Assert.That(diff.Conflicts[0].RelativePathUnderData, Is.EqualTo("scripts/conflict.json"));
			Assert.That(Encoding.UTF8.GetString(diff.Conflicts[0].LocalContent!), Does.Contain("windows-side"));
			Assert.That(Encoding.UTF8.GetString(diff.Conflicts[0].RemoteContent!), Does.Contain("mac-side"));
		});
	}

	[Test]
	public void Platform_compatibility_adapter_disables_os_exclusive_widgets_with_reason_and_restores_on_native_os()
	{
		var windowsProfileJson =
			"""
			{
			  "id": "78431ebb-0ebd-4767-86ca-3ba89997f6b0",
			  "name": "Main",
			  "defaultColumns": 5,
			  "defaultRows": 3,
			  "folders": [
			    {
			      "id": "folder-root",
			      "name": "Home",
			      "widgets": [
			        {
			          "id": "w-win-only",
			          "type": "ActionButton",
			          "requiredPlatform": "win-x64",
			          "enabled": true,
			          "data": "{\"label\":\"Windows Mixer\"}"
			        },
			        {
			          "id": "w-cross",
			          "type": "ActionButton",
			          "enabled": true,
			          "data": "{\"label\":\"Universal\"}"
			        }
			      ]
			    }
			  ]
			}
			""";

		var item = new CanonicalSnapshotItem(
			"profiles/78431ebb-0ebd-4767-86ca-3ba89997f6b0.json",
			Encoding.UTF8.GetBytes(windowsProfileJson),
			Sha256: "dummy",
			SizeBytes: windowsProfileJson.Length);

		var adaptedForMac = PlatformCompatibilityAdapter.AdaptItemForPlatform(item, "win-x64", "osx-arm64");
		using (var macDoc = JsonDocument.Parse(adaptedForMac))
		{
			var widgets = macDoc.RootElement.GetProperty("folders")[0].GetProperty("widgets");
			Assert.That(widgets.GetArrayLength(), Is.EqualTo(2));

			var winOnly = widgets[0];
			Assert.Multiple(() =>
			{
				Assert.That(winOnly.GetProperty("id").GetString(), Is.EqualTo("w-win-only"));
				Assert.That(winOnly.GetProperty("enabled").GetBoolean(), Is.False);
				Assert.That(winOnly.GetProperty(PlatformCompatibilityAdapter.DisabledOnPlatformProperty).GetBoolean(), Is.True);
				Assert.That(winOnly.GetProperty(PlatformCompatibilityAdapter.DisabledReasonProperty).GetString(), Does.Contain("windows"));
			});

			var universal = widgets[1];
			Assert.That(universal.GetProperty("enabled").GetBoolean(), Is.True);
		}

		var macItem = item with { Content = adaptedForMac };
		var restoredForWin = PlatformCompatibilityAdapter.AdaptItemForPlatform(macItem, "osx-arm64", "win-x64");
		using (var winDoc = JsonDocument.Parse(restoredForWin))
		{
			var winOnly = winDoc.RootElement.GetProperty("folders")[0].GetProperty("widgets")[0];
			Assert.Multiple(() =>
			{
				Assert.That(winOnly.GetProperty("enabled").GetBoolean(), Is.True);
				Assert.That(winOnly.TryGetProperty(PlatformCompatibilityAdapter.DisabledOnPlatformProperty, out _), Is.False);
			});
		}
	}

	[Test]
	public async Task Mutual_tls_channel_authenticates_mutually_pinned_peers_and_rejects_unpinned_certificates()
	{
		using var serverIdentity = PeerIdentityStore.CreateEphemeral("peer-server");
		using var pairedClientIdentity = PeerIdentityStore.CreateEphemeral("peer-client");
		using var rogueClientIdentity = PeerIdentityStore.CreateEphemeral("rogue-attacker");

		var serverCreds = new LanPeerCredentials();
		serverCreds.Update(new LanPeerConfigSnapshot(
			Guid.NewGuid(),
			pairedClientIdentity.PeerId,
			"127.0.0.1",
			47831,
			pairedClientIdentity.CertificateSha256Fingerprint,
			"server"));

		var tlsOptions = Options.Create(new LanSyncOptions
		{
			ListenAddress = IPAddress.Loopback,
			ListenPort = 0,
			AutoStartListener = false,
		});

		using var serverChannel = new LanPeerTlsChannel(serverIdentity, serverCreds, tlsOptions, Logger.None);
		serverChannel.StartListener((msg, _) => Task.FromResult(msg));
		var boundPort = serverChannel.BoundPort;
		Assert.That(boundPort, Is.GreaterThan(0));

		try
		{
			var clientCreds = new LanPeerCredentials();
			clientCreds.Update(new LanPeerConfigSnapshot(
				Guid.NewGuid(),
				serverIdentity.PeerId,
				"127.0.0.1",
				boundPort,
				serverIdentity.CertificateSha256Fingerprint,
				"client"));

			using var pairedClient = new LanPeerTlsChannel(pairedClientIdentity, clientCreds, tlsOptions, Logger.None);
			var ping = new LanSyncMessage(LanSyncMessage.CurrentProtocolVersion, LanSyncMessage.TypePing, "ping-1", pairedClientIdentity.PeerId, "win-x64");
			var pong = await pairedClient.SendAsync(ping);

			Assert.Multiple(() =>
			{
				Assert.That(pong.MessageType, Is.EqualTo(LanSyncMessage.TypePong));
				Assert.That(pong.OriginPeerId, Is.EqualTo("peer-server"));
				Assert.That(pong.AckStatus, Is.EqualTo("ok"));
			});

			using var rogueClient = new LanPeerTlsChannel(rogueClientIdentity, clientCreds, tlsOptions, Logger.None);
			var rogueEx = Assert.ThrowsAsync<LanPeerTransportException>(() => rogueClient.SendAsync(ping));
			Assert.That(rogueEx!.ErrorCode, Is.EqualTo("peer-auth-failed"));

			var wrongPinCreds = new LanPeerCredentials();
			wrongPinCreds.Update(new LanPeerConfigSnapshot(
				Guid.NewGuid(),
				serverIdentity.PeerId,
				"127.0.0.1",
				boundPort,
				new string('F', 64),
				"client"));
			using var wrongPinClient = new LanPeerTlsChannel(pairedClientIdentity, wrongPinCreds, tlsOptions, Logger.None);
			var pinEx = Assert.ThrowsAsync<LanPeerTransportException>(() => wrongPinClient.SendAsync(ping));
			Assert.That(pinEx!.ErrorCode, Is.EqualTo("peer-auth-failed"));
		}
		finally
		{
			await serverChannel.StopListenerAsync();
		}
	}

	[Test]
	public async Task Lan_peer_config_flow_exposes_local_fingerprint_and_persists_pinned_peer()
	{
		using var identity = PeerIdentityStore.CreateEphemeral("windows-kvm");
		var creds = new LanPeerCredentials();
		var flow = new LanPeerConfigFlow(identity, creds);
		var ctx = new FakeConfigFlowContext();

		var start = await flow.StartAsync(ctx, CancellationToken.None);
		Assert.That(start.Kind, Is.EqualTo(ConfigFlowResultKind.Step));
		Assert.That(start.NextStep!.Instructions[0].Values.Any(v => v.Value == identity.CertificateSha256Fingerprint), Is.True);

		var peerFingerprint = new string('a', 64);
		var complete = await flow.SubmitAsync(
			LanPeerConfigFlow.StepId,
			new Dictionary<string, object?>
			{
				[LanPeerConfigFlow.PeerIdField] = "mac-studio",
				[LanPeerConfigFlow.PeerEndpointField] = "192.168.1.42:47831",
				[LanPeerConfigFlow.PinnedFingerprintField] = peerFingerprint,
			},
			ctx,
			CancellationToken.None);

		Assert.Multiple(() =>
		{
			Assert.That(complete.Kind, Is.EqualTo(ConfigFlowResultKind.Complete));
			Assert.That(complete.Values![DeckSyncVaultConfigFlow.TargetTypeField].Value, Is.EqualTo(LanPeerConfigFlow.TargetTypeValue));
			Assert.That(complete.Values[LanPeerConfigFlow.PinnedFingerprintField].Value, Is.EqualTo(peerFingerprint.ToUpperInvariant()));
			Assert.That(complete.Values[LanPeerConfigFlow.PeerEndpointField].Value, Is.EqualTo("192.168.1.42:47831"));
		});
	}

	[Test]
	public async Task Two_paired_mtls_peers_converge_additively_without_prompt_suppress_echo_loops_and_record_okr1_telemetry()
	{
		using var fixtureA = new MacroDeckFixtureBuilder().WithStandardDeck();
		using var fixtureB = new MacroDeckFixtureBuilder().WithStandardDeck();

		await using var harnessA = CreateLanHarness(fixtureA, "peer-windows");
		await using var harnessB = CreateLanHarness(fixtureB, "peer-mac");
		await harnessA.InitializeIntegrationsAsync();
		await harnessB.InitializeIntegrationsAsync();

		var idA = harnessA.Services.GetRequiredService<PeerIdentityStore>();
		var idB = harnessB.Services.GetRequiredService<PeerIdentityStore>();
		var chanA = harnessA.Services.GetRequiredService<LanPeerTlsChannel>();
		var chanB = harnessB.Services.GetRequiredService<LanPeerTlsChannel>();
		var coordA = harnessA.Services.GetRequiredService<LanSyncCoordinator>();
		var coordB = harnessB.Services.GetRequiredService<LanSyncCoordinator>();

		chanA.StartListener(coordA.HandleIncomingBatchAsync);
		chanB.StartListener(coordB.HandleIncomingBatchAsync);

		try
		{
			harnessA.Services.GetRequiredService<LanPeerCredentials>().Update(new LanPeerConfigSnapshot(
				Guid.NewGuid(), idB.PeerId, "127.0.0.1", chanB.BoundPort, idB.CertificateSha256Fingerprint, idA.PeerId));
			harnessB.Services.GetRequiredService<LanPeerCredentials>().Update(new LanPeerConfigSnapshot(
				Guid.NewGuid(), idA.PeerId, "127.0.0.1", chanA.BoundPort, idA.CertificateSha256Fingerprint, idB.PeerId));

			// Establish identical initial baseline via first sync.
			var initialPush = await coordA.PushSyncToPeerAsync();
			Assert.That(initialPush.AckStatus, Is.EqualTo("applied"));

			// Add a new global variable + new button on Peer A (pure Bucket A additive changes -> zero prompts!).
			fixtureA.McpServer.UpsertVariable("var-new-topic", "stream_topic", JsonValue.Create("Coding Live"));
			fixtureA.McpServer.UpsertWidget("w-new-win", "folder-root", "ActionButton", 2, 1, new JsonObject { ["label"] = "Go Live" });

			var pushOutcome = await harnessA.Actions.ExecuteAsync(SyncWithLanPeerAction.ActionId);
			Assert.That(pushOutcome.Succeeded, Is.True);

			// Verify Peer B applied BOTH additive changes automatically with ZERO confirmation dialogs!
			Assert.Multiple(() =>
			{
				Assert.That(fixtureB.McpServer.GetGlobalVariables().Any(v => v["name"]?.GetValue<string>() == "stream_topic"), Is.True);
				Assert.That(fixtureB.McpServer.GetWidgets().Any(w => w["data"]?["label"]?.GetValue<string>() == "Go Live"), Is.True);
				Assert.That(harnessB.Context.NotificationService.Shown.Any(n => n.Options.Popup == MacroDeck.Sdk.Notifications.NotificationPopup.Dialog), Is.False);
			});

			// AD-7 / CM-1: Immediate echo push from Peer B back to Peer A must be suppressed with 0 ping-pong loops!
			var echoOutcome = await coordB.PushSyncToPeerAsync();
			Assert.Multiple(() =>
			{
				Assert.That(echoOutcome.SuppressedAsLoop, Is.True);
				Assert.That(echoOutcome.AckStatus, Is.EqualTo("suppressed-loop"));
				Assert.That(echoOutcome.TotalSuppressedLoops, Is.GreaterThanOrEqualTo(1));
			});

			// OKR-1 telemetry check on Peer A.
			var auditFileA = Path.Combine(fixtureA.PluginDataDirectory, "audit", "sync-audit.jsonl");
			var auditLines = await File.ReadAllLinesAsync(auditFileA);
			Assert.That(auditLines, Is.Not.Empty);
			var lanLine = auditLines.Last(static l => l.Contains("\"operation\":\"lan-sync\"", StringComparison.Ordinal));
			using var doc = JsonDocument.Parse(lanLine);
			Assert.Multiple(() =>
			{
				Assert.That(doc.RootElement.GetProperty("editDetectedUtc").GetString(), Is.Not.Null.And.Not.Empty);
				Assert.That(doc.RootElement.GetProperty("peerAckUtc").GetString(), Is.Not.Null.And.Not.Empty);
				Assert.That(doc.RootElement.GetProperty("durationMs").GetDouble(), Is.LessThan(5_000));
				Assert.That(doc.RootElement.GetProperty("conflictCount").GetInt32(), Is.EqualTo(0));
			});
		}
		finally
		{
			await chanA.StopListenerAsync();
			await chanB.StopListenerAsync();
		}
	}

	[Test]
	public async Task Two_sided_offline_edits_quarantine_conflict_surface_issue_and_resolve_live_via_action()
	{
		using var fixtureA = new MacroDeckFixtureBuilder().WithStandardDeck();
		using var fixtureB = new MacroDeckFixtureBuilder().WithStandardDeck();

		await using var harnessA = CreateLanHarness(fixtureA, "peer-windows");
		await using var harnessB = CreateLanHarness(fixtureB, "peer-mac");
		await harnessA.InitializeIntegrationsAsync();
		await harnessB.InitializeIntegrationsAsync();

		var idA = harnessA.Services.GetRequiredService<PeerIdentityStore>();
		var idB = harnessB.Services.GetRequiredService<PeerIdentityStore>();
		var chanB = harnessB.Services.GetRequiredService<LanPeerTlsChannel>();
		var coordA = harnessA.Services.GetRequiredService<LanSyncCoordinator>();
		var coordB = harnessB.Services.GetRequiredService<LanSyncCoordinator>();

		chanB.StartListener(coordB.HandleIncomingBatchAsync);
		try
		{
			harnessA.Services.GetRequiredService<LanPeerCredentials>().Update(new LanPeerConfigSnapshot(
				Guid.NewGuid(), idB.PeerId, "127.0.0.1", chanB.BoundPort, idB.CertificateSha256Fingerprint, idA.PeerId));
			harnessB.Services.GetRequiredService<LanPeerCredentials>().Update(new LanPeerConfigSnapshot(
				Guid.NewGuid(), idA.PeerId, "127.0.0.1", 47831, idA.CertificateSha256Fingerprint, idB.PeerId));

			await coordA.PushSyncToPeerAsync();

			// Both peers edit the same script offline in conflicting ways.
			fixtureA.McpServer.UpsertScript("toggle-mic", "Toggle Mic", description: "windows-edit");
			fixtureB.McpServer.UpsertScript("toggle-mic", "Toggle Mic", description: "mac-edit");

			var pushResult = await coordA.PushSyncToPeerAsync();
			Assert.Multiple(() =>
			{
				Assert.That(pushResult.AckStatus, Is.EqualTo("conflict-preserved"));
				Assert.That(pushResult.ConflictCount, Is.EqualTo(1));
				Assert.That(fixtureB.McpServer.GetScripts().Single(s => s["id"]?.GetValue<string>() == "toggle-mic")["description"]?.GetValue<string>(), Is.EqualTo("mac-edit"));
			});

			var conflictStoreB = harnessB.Services.GetRequiredService<SyncConflictStore>();
			var conflicts = await conflictStoreB.ListOpenConflictsAsync();
			Assert.That(conflicts, Has.Count.EqualTo(1));

			var issuesB = (await harnessB.Issues.GetIssuesAsync()).DataAs<IssueListResult>()!;
			Assert.That(issuesB.Issues.Any(static i => i.Id == PluginIntegration.SyncConflictsPendingIssueId), Is.True);

			// Owner resolves conflict explicitly choosing take-remote via ResolveSyncConflictAction -> applies live via MCP!
			var resolveOutcome = await harnessB.Actions.ExecuteAsync(
				ResolveSyncConflictAction.ActionId,
				new Dictionary<string, object?>
				{
					[ResolveSyncConflictAction.ConflictIdParameter] = conflicts[0].ConflictId,
					[ResolveSyncConflictAction.ResolutionParameter] = ResolveSyncConflictAction.ChoiceTakeRemote,
				});

			Assert.Multiple(async () =>
			{
				Assert.That(resolveOutcome.Succeeded, Is.True);
				Assert.That(fixtureB.McpServer.GetScripts().Single(s => s["id"]?.GetValue<string>() == "toggle-mic")["description"]?.GetValue<string>(), Is.EqualTo("windows-edit"));
				Assert.That(await conflictStoreB.ListOpenConflictsAsync(), Is.Empty);
			});

			var issuesAfterB = (await harnessB.Issues.GetIssuesAsync()).DataAs<IssueListResult>()!;
			Assert.That(issuesAfterB.Issues.Any(static i => i.Id == PluginIntegration.SyncConflictsPendingIssueId), Is.False);
		}
		finally
		{
			await chanB.StopListenerAsync();
		}
	}

	[Test]
	public async Task Three_paired_mtls_peers_sync_simultaneously_while_unpinned_fourth_peer_is_rejected()
	{
		using var fixtureWin = new MacroDeckFixtureBuilder().WithStandardDeck();
		using var fixtureMac = new MacroDeckFixtureBuilder().WithStandardDeck();
		using var fixtureLinux = new MacroDeckFixtureBuilder().WithStandardDeck();

		await using var harnessWin = CreateLanHarness(fixtureWin, "peer-windows");
		await using var harnessMac = CreateLanHarness(fixtureMac, "peer-mac");
		await using var harnessLinux = CreateLanHarness(fixtureLinux, "peer-linux");
		await harnessWin.InitializeIntegrationsAsync();
		await harnessMac.InitializeIntegrationsAsync();
		await harnessLinux.InitializeIntegrationsAsync();

		var idWin = harnessWin.Services.GetRequiredService<PeerIdentityStore>();
		var idMac = harnessMac.Services.GetRequiredService<PeerIdentityStore>();
		var idLinux = harnessLinux.Services.GetRequiredService<PeerIdentityStore>();
		var chanWin = harnessWin.Services.GetRequiredService<LanPeerTlsChannel>();
		var chanMac = harnessMac.Services.GetRequiredService<LanPeerTlsChannel>();
		var chanLinux = harnessLinux.Services.GetRequiredService<LanPeerTlsChannel>();
		var coordWin = harnessWin.Services.GetRequiredService<LanSyncCoordinator>();
		var coordMac = harnessMac.Services.GetRequiredService<LanSyncCoordinator>();
		var coordLinux = harnessLinux.Services.GetRequiredService<LanSyncCoordinator>();

		chanWin.StartListener(coordWin.HandleIncomingBatchAsync);
		chanMac.StartListener(coordMac.HandleIncomingBatchAsync);
		chanLinux.StartListener(coordLinux.HandleIncomingBatchAsync);

		try
		{
			harnessWin.Services.GetRequiredService<LanPeerCredentials>().ReplaceAll(
			[
				new LanPeerConfigSnapshot(Guid.NewGuid(), idMac.PeerId, "127.0.0.1", chanMac.BoundPort, idMac.CertificateSha256Fingerprint, idWin.PeerId),
				new LanPeerConfigSnapshot(Guid.NewGuid(), idLinux.PeerId, "127.0.0.1", chanLinux.BoundPort, idLinux.CertificateSha256Fingerprint, idWin.PeerId),
			]);
			harnessMac.Services.GetRequiredService<LanPeerCredentials>().ReplaceAll(
			[
				new LanPeerConfigSnapshot(Guid.NewGuid(), idWin.PeerId, "127.0.0.1", chanWin.BoundPort, idWin.CertificateSha256Fingerprint, idMac.PeerId),
				new LanPeerConfigSnapshot(Guid.NewGuid(), idLinux.PeerId, "127.0.0.1", chanLinux.BoundPort, idLinux.CertificateSha256Fingerprint, idMac.PeerId),
			]);
			harnessLinux.Services.GetRequiredService<LanPeerCredentials>().ReplaceAll(
			[
				new LanPeerConfigSnapshot(Guid.NewGuid(), idWin.PeerId, "127.0.0.1", chanWin.BoundPort, idWin.CertificateSha256Fingerprint, idLinux.PeerId),
				new LanPeerConfigSnapshot(Guid.NewGuid(), idMac.PeerId, "127.0.0.1", chanMac.BoundPort, idMac.CertificateSha256Fingerprint, idLinux.PeerId),
			]);

			await coordWin.PushSyncToAllPeersAsync();

			// Pure additive new global variable on Windows syncs to BOTH Mac and Linux live without prompts!
			fixtureWin.McpServer.UpsertVariable("var-3pc", "synced_to_3_pcs", JsonValue.Create("ok"));

			var outcome = await coordWin.PushSyncToAllPeersAsync();

			Assert.Multiple(() =>
			{
				Assert.That(outcome.AckStatus, Is.EqualTo("applied-live"));
				Assert.That(outcome.PeerOutcomes, Has.Count.EqualTo(2));
				Assert.That(fixtureMac.McpServer.GetGlobalVariables().Any(v => v["name"]?.GetValue<string>() == "synced_to_3_pcs"), Is.True);
				Assert.That(fixtureLinux.McpServer.GetGlobalVariables().Any(v => v["name"]?.GetValue<string>() == "synced_to_3_pcs"), Is.True);
			});

			using var rogueId = PeerIdentityStore.CreateEphemeral("rogue-pc");
			var rogueCreds = new LanPeerCredentials();
			rogueCreds.Update(new LanPeerConfigSnapshot(Guid.NewGuid(), idWin.PeerId, "127.0.0.1", chanWin.BoundPort, idWin.CertificateSha256Fingerprint, rogueId.PeerId));
			using var rogueChannel = new LanPeerTlsChannel(rogueId, rogueCreds, Options.Create(new LanSyncOptions()), Serilog.Log.Logger);
			var ping = new LanSyncMessage(LanSyncMessage.CurrentProtocolVersion, LanSyncMessage.TypePing, "rogue-1", rogueId.PeerId, "linux-x64");
			var ex = Assert.ThrowsAsync<LanPeerTransportException>(() => rogueChannel.SendAsync(ping));
			Assert.That(ex!.ErrorCode, Is.EqualTo("peer-auth-failed"));
		}
		finally
		{
			await chanWin.StopListenerAsync();
			await chanMac.StopListenerAsync();
			await chanLinux.StopListenerAsync();
		}
	}

	[Test]
	public async Task Dhcp_auto_discovery_resolves_auto_endpoint_and_syncs_live_over_mtls()
	{
		using var fixtureA = new MacroDeckFixtureBuilder().WithStandardDeck();
		using var fixtureB = new MacroDeckFixtureBuilder().WithStandardDeck();

		await using var harnessA = CreateLanHarness(fixtureA, "peer-windows");
		await using var harnessB = CreateLanHarness(fixtureB, "peer-linux");
		await harnessA.InitializeIntegrationsAsync();
		await harnessB.InitializeIntegrationsAsync();

		var idA = harnessA.Services.GetRequiredService<PeerIdentityStore>();
		var idB = harnessB.Services.GetRequiredService<PeerIdentityStore>();
		var chanB = harnessB.Services.GetRequiredService<LanPeerTlsChannel>();
		var coordA = harnessA.Services.GetRequiredService<LanSyncCoordinator>();
		var coordB = harnessB.Services.GetRequiredService<LanSyncCoordinator>();
		var discoveryA = harnessA.Services.GetRequiredService<LanPeerDiscoveryService>();
		var discoveryB = harnessB.Services.GetRequiredService<LanPeerDiscoveryService>();

		chanB.StartListener(coordB.HandleIncomingBatchAsync);

		try
		{
			harnessB.Services.GetRequiredService<LanPeerCredentials>().Update(new LanPeerConfigSnapshot(
				Guid.NewGuid(), idA.PeerId, "auto", LanSyncOptions.DefaultListenPort, idA.CertificateSha256Fingerprint, idB.PeerId));
			harnessA.Services.GetRequiredService<LanPeerCredentials>().Update(new LanPeerConfigSnapshot(
				Guid.NewGuid(), idB.PeerId, LanPeerCredentials.AutoEndpointHost, LanSyncOptions.DefaultListenPort, idB.CertificateSha256Fingerprint, idA.PeerId));

			var announcePayload = discoveryB.SerializePacket(LanPeerDiscoveryService.KindAnnounce);
			discoveryA.HandleDiscoveryDatagram(announcePayload, IPAddress.Loopback);
			discoveryA.RegisterDiscoveredPeer(new DiscoveredLanPeer(
				idB.PeerId,
				idB.CertificateSha256Fingerprint,
				"127.0.0.1",
				chanB.BoundPort,
				"linux-x64",
				harnessA.Services.GetRequiredService<TimeProvider>().GetUtcNow().ToUniversalTime()));

			await coordA.PushSyncToAllPeersAsync();

			fixtureA.McpServer.UpsertVariable("var-dhcp", "dhcp_synced", JsonValue.Create("true"));

			var outcome = await coordA.PushSyncToAllPeersAsync();
			Assert.Multiple(() =>
			{
				Assert.That(outcome.AckStatus, Is.EqualTo("applied-live"));
				Assert.That(fixtureB.McpServer.GetGlobalVariables().Any(v => v["name"]?.GetValue<string>() == "dhcp_synced"), Is.True);
			});
		}
		finally
		{
			await chanB.StopListenerAsync();
		}
	}

	[Test]
	public async Task Lan_peer_config_flow_surfaces_discovered_peers_and_defaults_to_auto_dhcp_endpoint()
	{
		using var identity = PeerIdentityStore.CreateEphemeral("windows-kvm");
		var creds = new LanPeerCredentials();
		var discovery = new LanPeerDiscoveryService(
			identity,
			Options.Create(new LanSyncOptions { DiscoveryPort = 0 }),
			TimeProvider.System,
			Serilog.Log.Logger);

		var linuxFingerprint = new string('B', 64);
		discovery.RegisterDiscoveredPeer(new DiscoveredLanPeer(
			"linux-desktop",
			linuxFingerprint,
			"192.168.0.77",
			47831,
			"linux-x64",
			DateTimeOffset.UtcNow));

		var flow = new LanPeerConfigFlow(identity, creds, discovery);
		var ctx = new FakeConfigFlowContext();

		var start = await flow.StartAsync(ctx, CancellationToken.None);
		Assert.Multiple(() =>
		{
			Assert.That(start.Kind, Is.EqualTo(ConfigFlowResultKind.Step));
			Assert.That(start.NextStep!.Instructions, Has.Count.EqualTo(2));
			Assert.That(start.NextStep.Instructions[1].Values.Any(v => v.Value == linuxFingerprint), Is.True);
		});

		var originalFingerprint = identity.CertificateSha256Fingerprint;
		var completeAuto = await flow.SubmitAsync(
			LanPeerConfigFlow.StepId,
			new Dictionary<string, object?>
			{
				[LanPeerConfigFlow.OriginHostIdField] = "PC-Escritorio-Windows",
				[LanPeerConfigFlow.DiscoveredPeerField] = linuxFingerprint,
				[LanPeerConfigFlow.PeerIdField] = "",
				[LanPeerConfigFlow.PeerEndpointField] = "",
				[LanPeerConfigFlow.PinnedFingerprintField] = "",
			},
			ctx,
			CancellationToken.None);

		Assert.Multiple(() =>
		{
			Assert.That(completeAuto.Kind, Is.EqualTo(ConfigFlowResultKind.Complete));
			Assert.That(completeAuto.Values![LanPeerConfigFlow.PeerIdField].Value, Is.EqualTo("linux-desktop"));
			Assert.That(completeAuto.Values[LanPeerConfigFlow.PinnedFingerprintField].Value, Is.EqualTo(linuxFingerprint));
			Assert.That(completeAuto.Values[LanPeerConfigFlow.PeerEndpointField].Value, Is.EqualTo("auto"));
			Assert.That(identity.PeerId, Is.EqualTo("PC-Escritorio-Windows"));
			Assert.That(identity.CertificateSha256Fingerprint, Is.EqualTo(originalFingerprint));
		});
	}

	[Test]
	public async Task Rename_local_machine_action_persists_new_peer_name_without_changing_mtls_fingerprint()
	{
		using var fixture = new MacroDeckFixtureBuilder().WithStandardDeck();

		await using var harness = CreateLanHarness(fixture, "Initial-PC");
		await harness.InitializeIntegrationsAsync();

		// Use persistent PeerIdentityStore in plugin data dir to verify persistence across reloads.
		var resolver = harness.Services.GetRequiredService<HostPathResolver>();
		using var persistent = new PeerIdentityStore(resolver);
		var fpBefore = persistent.CertificateSha256Fingerprint;
		persistent.SetPeerId("Meu-PC-Principal");

		using var reloaded = new PeerIdentityStore(resolver);
		Assert.Multiple(() =>
		{
			Assert.That(reloaded.PeerId, Is.EqualTo("Meu-PC-Principal"));
			Assert.That(reloaded.CertificateSha256Fingerprint, Is.EqualTo(fpBefore));
		});

		var outcome = await harness.Actions.ExecuteAsync(
			RenameLocalMachineAction.ActionId,
			new Dictionary<string, object?> { [RenameLocalMachineAction.MachineNameParameter] = "Meu-PC-Acao" });
		Assert.That(outcome.Succeeded, Is.True);
		Assert.That(harness.Services.GetRequiredService<PeerIdentityStore>().PeerId, Is.EqualTo("Meu-PC-Acao"));
	}

	private static PluginTestHarness CreateLanHarness(MacroDeckFixtureBuilder fixture, string peerId)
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
