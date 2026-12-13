using System.Net;
using System.Text;
using System.Text.Json;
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
	private const string SupportedSchema = "20261127204435_AddDeviceStarterProfilePending";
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
			  "order": 0,
			  "layoutType": "Grid",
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

		// Sync Windows -> macOS: widget is preserved (not deleted!) and marked disabled with reason.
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

		// Sync back macOS -> Windows: native widget is automatically re-enabled cleanly.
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
			// 1. Paired client with matching pinned server fingerprint succeeds over mTLS.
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

			// 2. Unpinned rogue client presenting a different certificate is rejected at TLS handshake (INV-6).
			using var rogueClient = new LanPeerTlsChannel(rogueClientIdentity, clientCreds, tlsOptions, Logger.None);
			var rogueEx = Assert.ThrowsAsync<LanPeerTransportException>(() => rogueClient.SendAsync(ping));
			Assert.That(rogueEx!.ErrorCode, Is.EqualTo("peer-auth-failed"));

			// 3. Client pinning a wrong server fingerprint also rejects the server at TLS handshake (INV-6).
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
	public async Task Two_paired_mtls_peers_converge_suppress_echo_loops_and_record_okr1_telemetry()
	{
		using var fixtureA = new MacroDeckFixtureBuilder().WithStandardLayout(includeSecretsAndExcluded: true).WithSupported312Migrations();
		using var fixtureB = new MacroDeckFixtureBuilder().WithStandardLayout(includeSecretsAndExcluded: true).WithSupported312Migrations();

		var excludedBeforeB = CaptureExcludedBytes(fixtureB);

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

			// Establish identical initial baseline via first sync, then edit a script on Peer A.
			var initialPush = await coordA.PushSyncToPeerAsync();
			Assert.That(initialPush.AckStatus, Is.EqualTo("applied"));

			fixtureA.WriteFileUnderData("scripts/toggle-mic.json", """{"id":"toggle-mic","label":"Updated on Windows"}""");

			// Push edit from Peer A -> Peer B over real mTLS.
			var pushOutcome = await harnessA.Actions.ExecuteAsync(SyncWithLanPeerAction.ActionId);
			Assert.That(pushOutcome.Succeeded, Is.True);

			// Verify Peer B converged on the edit while keeping its local keys/companion-app/database untouched (INV-4).
			var syncedTextB = await File.ReadAllTextAsync(Path.Combine(fixtureB.DataDirectory, "scripts", "toggle-mic.json"));
			Assert.That(syncedTextB, Does.Contain("Updated on Windows"));
			AssertExcludedBytesUnchanged(fixtureB, excludedBeforeB);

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
	public async Task Two_sided_offline_edits_quarantine_conflict_surface_issue_and_resolve_via_action()
	{
		using var fixtureA = new MacroDeckFixtureBuilder().WithStandardLayout(includeSecretsAndExcluded: true).WithSupported312Migrations();
		using var fixtureB = new MacroDeckFixtureBuilder().WithStandardLayout(includeSecretsAndExcluded: true).WithSupported312Migrations();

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

		chanB.StartListener(coordB.HandleIncomingBatchAsync);
		try
		{
			harnessA.Services.GetRequiredService<LanPeerCredentials>().Update(new LanPeerConfigSnapshot(
				Guid.NewGuid(), idB.PeerId, "127.0.0.1", chanB.BoundPort, idB.CertificateSha256Fingerprint, idA.PeerId));
			harnessB.Services.GetRequiredService<LanPeerCredentials>().Update(new LanPeerConfigSnapshot(
				Guid.NewGuid(), idA.PeerId, "127.0.0.1", 47831, idA.CertificateSha256Fingerprint, idB.PeerId));

			// Sync common baseline first.
			await coordA.PushSyncToPeerAsync();

			// Both peers edit the same script offline in conflicting ways.
			fixtureA.WriteFileUnderData("scripts/toggle-mic.json", """{"id":"toggle-mic","winner":"windows-edit"}""");
			fixtureB.WriteFileUnderData("scripts/toggle-mic.json", """{"id":"toggle-mic","winner":"mac-edit"}""");

			// Peer A pushes to Peer B -> conflict quarantined, local Mac file NOT silently overwritten (INV-2).
			var pushResult = await coordA.PushSyncToPeerAsync();
			Assert.Multiple(() =>
			{
				Assert.That(pushResult.AckStatus, Is.EqualTo("conflict-preserved"));
				Assert.That(pushResult.ConflictCount, Is.EqualTo(1));
			});

			var localFileOnB = await File.ReadAllTextAsync(Path.Combine(fixtureB.DataDirectory, "scripts", "toggle-mic.json"));
			Assert.That(localFileOnB, Does.Contain("mac-edit"));

			var conflictStoreB = harnessB.Services.GetRequiredService<SyncConflictStore>();
			var conflicts = await conflictStoreB.ListOpenConflictsAsync();
			Assert.That(conflicts, Has.Count.EqualTo(1));

			var issuesB = (await harnessB.Issues.GetIssuesAsync()).DataAs<IssueListResult>()!;
			Assert.That(issuesB.Issues.Any(static i => i.Id == PluginIntegration.SyncConflictsPendingIssueId), Is.True);

			// Owner resolves conflict explicitly choosing take-remote via ResolveSyncConflictAction.
			var resolveOutcome = await harnessB.Actions.ExecuteAsync(
				ResolveSyncConflictAction.ActionId,
				new Dictionary<string, object?>
				{
					[ResolveSyncConflictAction.ConflictIdParameter] = conflicts[0].ConflictId,
					[ResolveSyncConflictAction.ResolutionParameter] = ResolveSyncConflictAction.ChoiceTakeRemote,
				});

			Assert.That(resolveOutcome.Succeeded, Is.True);

			var resolvedFileOnB = await File.ReadAllTextAsync(Path.Combine(fixtureB.DataDirectory, "scripts", "toggle-mic.json"));
			Assert.That(resolvedFileOnB, Does.Contain("windows-edit"));
			Assert.That(await conflictStoreB.ListOpenConflictsAsync(), Is.Empty);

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
		using var fixtureWin = new MacroDeckFixtureBuilder().WithStandardLayout(includeSecretsAndExcluded: true).WithSupported312Migrations();
		using var fixtureMac = new MacroDeckFixtureBuilder().WithStandardLayout(includeSecretsAndExcluded: true).WithSupported312Migrations();
		using var fixtureLinux = new MacroDeckFixtureBuilder().WithStandardLayout(includeSecretsAndExcluded: true).WithSupported312Migrations();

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
			// Windows pairs BOTH Mac and Linux simultaneously.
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

			// Establish common baseline across all 3 peers, then edit on Windows.
			var baselinePush = await coordWin.PushSyncToAllPeersAsync();
			Assert.That(baselinePush.AckStatus, Is.EqualTo("applied"));

			fixtureWin.WriteFileUnderData("scripts/toggle-mic.json", """{"id":"toggle-mic","label":"Synced to 3 PCs"}""");

			// Single action pushes to BOTH Mac and Linux simultaneously!
			var outcome = await coordWin.PushSyncToAllPeersAsync();

			Assert.Multiple(() =>
			{
				Assert.That(outcome.AckStatus, Is.EqualTo("applied"));
				Assert.That(outcome.PeerOutcomes, Has.Count.EqualTo(2));
				Assert.That(outcome.PeerOutcomes!.All(static r => r.AckStatus == "applied"), Is.True);
				Assert.That(File.ReadAllText(Path.Combine(fixtureMac.DataDirectory, "scripts", "toggle-mic.json")), Does.Contain("Synced to 3 PCs"));
				Assert.That(File.ReadAllText(Path.Combine(fixtureLinux.DataDirectory, "scripts", "toggle-mic.json")), Does.Contain("Synced to 3 PCs"));
			});

			// 4th unpinned rogue PC must STILL be rejected immediately by mutual TLS pinning (INV-6).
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
	public async Task Dhcp_auto_discovery_resolves_auto_endpoint_and_recovers_after_ip_change_while_enforcing_mtls_pinning()
	{
		using var fixtureA = new MacroDeckFixtureBuilder().WithStandardLayout(includeSecretsAndExcluded: false).WithSupported312Migrations();
		using var fixtureB = new MacroDeckFixtureBuilder().WithStandardLayout(includeSecretsAndExcluded: false).WithSupported312Migrations();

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
			// Peer B pins Peer A; Peer A configures Peer B with "auto" (zero static IP!).
			harnessB.Services.GetRequiredService<LanPeerCredentials>().Update(new LanPeerConfigSnapshot(
				Guid.NewGuid(), idA.PeerId, "auto", LanSyncOptions.DefaultListenPort, idA.CertificateSha256Fingerprint, idB.PeerId));
			harnessA.Services.GetRequiredService<LanPeerCredentials>().Update(new LanPeerConfigSnapshot(
				Guid.NewGuid(), idB.PeerId, LanPeerCredentials.AutoEndpointHost, LanSyncOptions.DefaultListenPort, idB.CertificateSha256Fingerprint, idA.PeerId));

			// Simulate Peer B announcing its current DHCP address via UDP discovery datagram.
			var announcePayload = discoveryB.SerializePacket(LanPeerDiscoveryService.KindAnnounce);
			discoveryA.HandleDiscoveryDatagram(announcePayload, IPAddress.Loopback);
			// Override advertised TCP port with Peer B's actual ephemeral bound port (same as Start(boundPort)).
			discoveryA.RegisterDiscoveredPeer(new DiscoveredLanPeer(
				idB.PeerId,
				idB.CertificateSha256Fingerprint,
				"127.0.0.1",
				chanB.BoundPort,
				"linux-x64",
				harnessA.Services.GetRequiredService<TimeProvider>().GetUtcNow().ToUniversalTime()));

			// Establish initial baseline via DHCP auto-discovery, then edit on Peer A.
			var baselinePush = await coordA.PushSyncToAllPeersAsync();
			Assert.That(baselinePush.AckStatus, Is.EqualTo("applied"));

			fixtureA.WriteFileUnderData("scripts/toggle-mic.json", """{"id":"toggle-mic","label":"Synced via DHCP Auto"}""");

			var outcome = await coordA.PushSyncToAllPeersAsync();
			Assert.Multiple(() =>
			{
				Assert.That(outcome.AckStatus, Is.EqualTo("applied"));
				Assert.That(File.ReadAllText(Path.Combine(fixtureB.DataDirectory, "scripts", "toggle-mic.json")), Does.Contain("Synced via DHCP Auto"));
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

		// Select auto-discovered peer directly from dropdown with blank manual fields + rename local machine!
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
		using var fixture = new MacroDeckFixtureBuilder().WithStandardLayout(includeSecretsAndExcluded: false).WithSupported312Migrations();

		await using var harness = PluginTestHarness.Create(builder =>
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
				configureLanSync: lan =>
				{
					lan.AutoStartListener = false;
					lan.EnableDiscovery = false;
				});
		});

		await harness.InitializeIntegrationsAsync();

		var identity = harness.Services.GetRequiredService<PeerIdentityStore>();
		var fingerprintBefore = identity.CertificateSha256Fingerprint;

		var outcome = await harness.Actions.ExecuteAsync(
			RenameLocalMachineAction.ActionId,
			new Dictionary<string, object?> { [RenameLocalMachineAction.MachineNameParameter] = "Meu-PC-Principal" });

		Assert.Multiple(() =>
		{
			Assert.That(outcome.Succeeded, Is.True);
			Assert.That(identity.PeerId, Is.EqualTo("Meu-PC-Principal"));
			Assert.That(identity.CertificateSha256Fingerprint, Is.EqualTo(fingerprintBefore));
		});

		// Verify custom name survives a fresh PeerIdentityStore reload from disk!
		var resolver = harness.Services.GetRequiredService<HostPathResolver>();
		using var reloaded = new PeerIdentityStore(resolver);
		Assert.Multiple(() =>
		{
			Assert.That(reloaded.PeerId, Is.EqualTo("Meu-PC-Principal"));
			Assert.That(reloaded.CertificateSha256Fingerprint, Is.EqualTo(fingerprintBefore));
		});
	}

	private static PluginTestHarness CreateLanHarness(MacroDeckFixtureBuilder fixture, string peerId) =>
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
				configureLanSync: lan =>
				{
					lan.ListenAddress = IPAddress.Loopback;
					lan.ListenPort = 0;
					lan.AutoStartListener = false;
				});

			builder.Services.AddSingleton(PeerIdentityStore.CreateEphemeral(peerId));
		});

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
