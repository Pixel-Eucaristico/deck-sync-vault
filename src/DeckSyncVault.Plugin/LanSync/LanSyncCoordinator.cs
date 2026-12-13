using System.Runtime.InteropServices;
using System.Security.Cryptography;
using DeckSyncVault.Plugin.HostStorage;
using DeckSyncVault.Plugin.Snapshots;
using Serilog;

namespace DeckSyncVault.Plugin.LanSync;

public enum ConflictResolutionChoice
{
	KeepLocal = 0,
	TakeRemote = 1,
}

public sealed record LanPeerPushEntryOutcome(
	string PeerId,
	string AckStatus,
	int AppliedCount,
	int ConflictCount,
	double DurationMs,
	string? ErrorCode = null);

public sealed record LanPushSyncOutcome(
	string BatchId,
	string AckStatus,
	bool SuppressedAsLoop,
	int AppliedCount,
	int ConflictCount,
	DateTimeOffset EditDetectedUtc,
	DateTimeOffset PeerAckUtc,
	double DurationMs,
	long TotalSuppressedLoops,
	AuditWriteResult AuditWrite,
	IReadOnlyList<LanPeerPushEntryOutcome>? PeerOutcomes = null);

public sealed record ConflictResolutionOutcome(
	string ConflictId,
	string RelativePathUnderData,
	ConflictResolutionChoice Choice,
	DeckApplyResult? ApplyResult,
	int RemainingConflictCount);

/// <summary>
/// Orchestrates loop-free bidirectional LAN peer sync over mutual TLS (INV-6, CM-1),
/// three-way diffing and explicit conflict quarantine (INV-2, OKR-2), cross-OS widget preservation,
/// atomic pre-change apply/rollback (INV-1, INV-3, INV-5), and OKR-1 UTC telemetry.
/// </summary>
public sealed class LanSyncCoordinator
{
	private readonly HostStateAdapter _hostStateAdapter;
	private readonly StagedApplyCoordinator _applyCoordinator;
	private readonly CanonicalSnapshotPackager _packager;
	private readonly PeerIdentityStore _identityStore;
	private readonly LanPeerCredentials _peerCredentials;
	private readonly LanPeerTlsChannel _tlsChannel;
	private readonly LanPeerDiscoveryService? _discoveryService;
	private readonly SyncConflictStore _conflictStore;
	private readonly LoopSuppressionTracker _loopTracker;
	private readonly SyncAuditLogger _auditLogger;
	private readonly TimeProvider _timeProvider;
	private readonly ILogger _logger;

	public LanSyncCoordinator(
		HostStateAdapter hostStateAdapter,
		StagedApplyCoordinator applyCoordinator,
		CanonicalSnapshotPackager packager,
		PeerIdentityStore identityStore,
		LanPeerCredentials peerCredentials,
		LanPeerTlsChannel tlsChannel,
		SyncConflictStore conflictStore,
		LoopSuppressionTracker loopTracker,
		SyncAuditLogger auditLogger,
		TimeProvider timeProvider,
		ILogger logger,
		LanPeerDiscoveryService? discoveryService = null)
	{
		_hostStateAdapter = hostStateAdapter ?? throw new ArgumentNullException(nameof(hostStateAdapter));
		_applyCoordinator = applyCoordinator ?? throw new ArgumentNullException(nameof(applyCoordinator));
		_packager = packager ?? throw new ArgumentNullException(nameof(packager));
		_identityStore = identityStore ?? throw new ArgumentNullException(nameof(identityStore));
		_peerCredentials = peerCredentials ?? throw new ArgumentNullException(nameof(peerCredentials));
		_tlsChannel = tlsChannel ?? throw new ArgumentNullException(nameof(tlsChannel));
		_discoveryService = discoveryService;
		_conflictStore = conflictStore ?? throw new ArgumentNullException(nameof(conflictStore));
		_loopTracker = loopTracker ?? throw new ArgumentNullException(nameof(loopTracker));
		_auditLogger = auditLogger ?? throw new ArgumentNullException(nameof(auditLogger));
		_timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
		_logger = (logger ?? throw new ArgumentNullException(nameof(logger))).ForContext<LanSyncCoordinator>();
	}

	/// <summary>
	/// Optional callback invoked when incoming sync creates quarantined conflicts or requires restart confirmation.
	/// </summary>
	internal Action<int>? OnPendingConflictsChanged { get; set; }

	/// <summary>
	/// Optional callback invoked when an incoming LAN sync commits changes on disk requiring host restart (AD-3).
	/// </summary>
	internal Action<string, string>? OnRemoteApplyRestartRequired { get; set; }

	/// <summary>
	/// Captures the local Macro Deck state and pushes it to all paired LAN peers (or a specific
	/// <paramref name="targetPeerId"/> when provided) over mutual TLS, suppressing echo loops (CM-1)
	/// and recording OKR-1 latency telemetry (<c>edit_detected_utc</c> to <c>peer_ack_utc</c>).
	/// </summary>
	public Task<LanPushSyncOutcome> PushSyncToPeerAsync(
		DateTimeOffset? editDetectedUtc = null,
		CancellationToken cancellationToken = default) =>
		PushSyncToAllPeersAsync(targetPeerId: null, editDetectedUtc, cancellationToken);

	/// <summary>
	/// Captures the local Macro Deck state once and pushes it to every configured LAN peer (or a single
	/// named peer when <paramref name="targetPeerId"/> is supplied). Continues syncing reachable peers
	/// when another peer is temporarily offline, failing only if every targeted peer fails.
	/// </summary>
	public async Task<LanPushSyncOutcome> PushSyncToAllPeersAsync(
		string? targetPeerId = null,
		DateTimeOffset? editDetectedUtc = null,
		CancellationToken cancellationToken = default)
	{
		var detectedUtc = (editDetectedUtc ?? _timeProvider.GetUtcNow()).ToUniversalTime();
		IReadOnlyList<LanPeerConfigSnapshot> targetPeers;
		if (!string.IsNullOrWhiteSpace(targetPeerId))
		{
			var matched = _peerCredentials.FindByPeerId(targetPeerId)
				?? throw new LanPeerTransportException("not-configured", $"Paired LAN peer '{targetPeerId.Trim()}' was not found.");
			targetPeers = [matched];
		}
		else
		{
			targetPeers = _peerCredentials.Peers;
			if (targetPeers.Count == 0)
			{
				throw new LanPeerTransportException("not-configured", "No paired LAN peer is configured.");
			}
		}

		var localSnapshot = await _packager
			.CaptureFromHostAsync(_identityStore.PeerId, reason: "lan-sync-push", cancellationToken)
			.ConfigureAwait(false);

		var batchId = $"lan-{detectedUtc:yyyyMMddTHHmmssZ}-{Guid.NewGuid().ToString("N")[..8]}";

		// AD-7 / CM-1: Suppress outgoing echo if current local state hash matches a recently applied remote batch.
		if (_loopTracker.ShouldSuppressOutgoingEcho(localSnapshot.Manifest.PayloadSha256))
		{
			var ackUtc = _timeProvider.GetUtcNow().ToUniversalTime();
			var suppressedAudit = await _auditLogger
				.RecordLanSyncAsync(
					outcome: "suppressed-loop",
					batchId: batchId,
					originPeerId: _identityStore.PeerId,
					manifestSha256: localSnapshot.Manifest.PayloadSha256,
					editDetectedUtc: detectedUtc,
					peerAckUtc: ackUtc,
					conflictCount: 0,
					suppressedLoopCount: _loopTracker.SuppressedLoopCount,
					verifiedZeroExclusions: true,
					detail: "Suppressed outgoing echo matching recently applied remote batch (AD-7).",
					cancellationToken: cancellationToken)
				.ConfigureAwait(false);

			return new LanPushSyncOutcome(
				BatchId: batchId,
				AckStatus: "suppressed-loop",
				SuppressedAsLoop: true,
				AppliedCount: 0,
				ConflictCount: 0,
				EditDetectedUtc: detectedUtc,
				PeerAckUtc: ackUtc,
				DurationMs: 0,
				TotalSuppressedLoops: _loopTracker.SuppressedLoopCount,
				AuditWrite: suppressedAudit,
				PeerOutcomes: []);
		}

		var compressedPayload = CanonicalSnapshotPackager.SerializeCompressedPayload(localSnapshot);
		var message = new LanSyncMessage(
			ProtocolVersion: LanSyncMessage.CurrentProtocolVersion,
			MessageType: LanSyncMessage.TypeSyncBatch,
			BatchId: batchId,
			OriginPeerId: _identityStore.PeerId,
			OriginPlatform: localSnapshot.Manifest.HostPlatform,
			HostSchemaVersion: localSnapshot.Manifest.HostSchemaVersion,
			ManifestSha256: localSnapshot.Manifest.PayloadSha256,
			SentAtUtc: _timeProvider.GetUtcNow().ToUniversalTime(),
			CompressedSnapshotPayloadBase64: Convert.ToBase64String(compressedPayload));

		var perPeerResults = new List<LanPeerPushEntryOutcome>(targetPeers.Count);
		LanPeerTransportException? firstError = null;
		LanPeerTransportException? authError = null;
		var succeededCount = 0;
		var totalApplied = 0;
		var totalConflicts = 0;
		var allConvergedCleanly = true;
		var allSuppressed = true;
		var latestAckUtc = detectedUtc;

		foreach (var peer in targetPeers)
		{
			try
			{
				var ack = await SendWithDhcpDiscoveryAsync(peer, message, cancellationToken).ConfigureAwait(false);
				var peerAckUtc = (ack.PeerAckUtc ?? _timeProvider.GetUtcNow()).ToUniversalTime();
				if (peerAckUtc > latestAckUtc)
				{
					latestAckUtc = peerAckUtc;
				}

				var peerDurationMs = Math.Max(0, (peerAckUtc - detectedUtc).TotalMilliseconds);
				var ackStatus = ack.AckStatus ?? "unknown";
				succeededCount++;
				totalApplied += ack.AppliedCount;
				totalConflicts += ack.ConflictCount;

				if (!string.Equals(ackStatus, "applied", StringComparison.OrdinalIgnoreCase) || ack.ConflictCount > 0)
				{
					allConvergedCleanly = false;
				}

				if (!string.Equals(ackStatus, "suppressed-loop", StringComparison.OrdinalIgnoreCase))
				{
					allSuppressed = false;
				}

				perPeerResults.Add(new LanPeerPushEntryOutcome(
					PeerId: peer.PeerId,
					AckStatus: ackStatus,
					AppliedCount: ack.AppliedCount,
					ConflictCount: ack.ConflictCount,
					DurationMs: peerDurationMs));
			}
			catch (LanPeerTransportException ex)
			{
				allConvergedCleanly = false;
				allSuppressed = false;
				firstError ??= ex;
				if (string.Equals(ex.ErrorCode, "peer-auth-failed", StringComparison.Ordinal))
				{
					authError ??= ex;
				}

				_logger.Warning("LAN sync push to peer {PeerId} failed ({ErrorCode}).", peer.PeerId, ex.ErrorCode);
				perPeerResults.Add(new LanPeerPushEntryOutcome(
					PeerId: peer.PeerId,
					AckStatus: "failed",
					AppliedCount: 0,
					ConflictCount: 0,
					DurationMs: Math.Max(0, (_timeProvider.GetUtcNow().ToUniversalTime() - detectedUtc).TotalMilliseconds),
					ErrorCode: ex.ErrorCode));
			}
		}

		if (succeededCount == 0)
		{
			throw authError ?? firstError ?? new LanPeerTransportException("unreachable", "No paired LAN peers could be reached.");
		}

		var aggregateAckStatus = targetPeers.Count == 1
			? perPeerResults[0].AckStatus
			: allSuppressed
				? "suppressed-loop"
				: succeededCount < targetPeers.Count
					? "partial"
					: totalConflicts > 0
						? "conflicts-preserved"
						: allConvergedCleanly
							? "applied"
							: "no-op";

		var durationMs = Math.Max(0, (latestAckUtc - detectedUtc).TotalMilliseconds);

		if (allConvergedCleanly && succeededCount == targetPeers.Count && totalConflicts == 0)
		{
			var baselineHashes = localSnapshot.Items.ToDictionary(
				static i => i.RelativePathUnderData,
				static i => i.Sha256,
				StringComparer.OrdinalIgnoreCase);

			await _conflictStore
				.SaveBaselineAsync(
					new SyncBaselineState(
						SyncBaselineState.CurrentFormatVersion,
						latestAckUtc,
						_identityStore.PeerId,
						baselineHashes),
					cancellationToken)
				.ConfigureAwait(false);
		}

		var peerSummary = string.Join(", ", perPeerResults.Select(static r => $"{r.PeerId}={r.AckStatus}"));
		var auditWrite = await _auditLogger
			.RecordLanSyncAsync(
				outcome: aggregateAckStatus,
				batchId: batchId,
				originPeerId: _identityStore.PeerId,
				manifestSha256: localSnapshot.Manifest.PayloadSha256,
				editDetectedUtc: detectedUtc,
				peerAckUtc: latestAckUtc,
				conflictCount: totalConflicts,
				suppressedLoopCount: _loopTracker.SuppressedLoopCount,
				verifiedZeroExclusions: true,
				detail: $"Pushed LAN sync batch to {succeededCount}/{targetPeers.Count} peer(s) [{peerSummary}] (applied={totalApplied}, conflicts={totalConflicts}).",
				cancellationToken: cancellationToken)
			.ConfigureAwait(false);

		return new LanPushSyncOutcome(
			BatchId: batchId,
			AckStatus: aggregateAckStatus,
			SuppressedAsLoop: string.Equals(aggregateAckStatus, "suppressed-loop", StringComparison.OrdinalIgnoreCase),
			AppliedCount: totalApplied,
			ConflictCount: totalConflicts,
			EditDetectedUtc: detectedUtc,
			PeerAckUtc: latestAckUtc,
			DurationMs: durationMs,
			TotalSuppressedLoops: _loopTracker.SuppressedLoopCount,
			AuditWrite: auditWrite,
			PeerOutcomes: perPeerResults);
	}

	private async Task<LanSyncMessage> SendWithDhcpDiscoveryAsync(
		LanPeerConfigSnapshot peer,
		LanSyncMessage message,
		CancellationToken cancellationToken)
	{
		if (peer.IsAutoDiscovery)
		{
			if (_discoveryService is null)
			{
				throw new LanPeerTransportException(
					"unreachable",
					$"LAN auto-discovery is unavailable to resolve DHCP address for peer '{peer.PeerId}'.");
			}

			var discovered = await _discoveryService
				.ResolvePeerEndpointAsync(peer.PinnedCertificateSha256, forceRefresh: false, cancellationToken)
				.ConfigureAwait(false);

			if (discovered is null)
			{
				throw new LanPeerTransportException(
					"unreachable",
					$"Could not discover peer '{peer.PeerId}' on the local network.");
			}

			var resolvedPeer = peer with { PeerHost = discovered.HostAddress, PeerPort = discovered.TcpPort };
			try
			{
				return await _tlsChannel.SendAsync(resolvedPeer, message, cancellationToken).ConfigureAwait(false);
			}
			catch (LanPeerTransportException ex) when (ex.ErrorCode is "unreachable" or "timeout")
			{
				// Cached DHCP IP may have changed since last beacon: force one fresh UDP LAN probe and retry.
				var refreshed = await _discoveryService
					.ResolvePeerEndpointAsync(peer.PinnedCertificateSha256, forceRefresh: true, cancellationToken)
					.ConfigureAwait(false);

				if (refreshed is null
					|| (string.Equals(refreshed.HostAddress, discovered.HostAddress, StringComparison.OrdinalIgnoreCase)
						&& refreshed.TcpPort == discovered.TcpPort))
				{
					throw;
				}

				var refreshedPeer = peer with { PeerHost = refreshed.HostAddress, PeerPort = refreshed.TcpPort };
				return await _tlsChannel.SendAsync(refreshedPeer, message, cancellationToken).ConfigureAwait(false);
			}
		}

		try
		{
			return await _tlsChannel.SendAsync(peer, message, cancellationToken).ConfigureAwait(false);
		}
		catch (LanPeerTransportException ex) when (ex.ErrorCode is "unreachable" or "timeout" && _discoveryService is not null)
		{
			// Fallback to DHCP auto-discovery if a previously saved IP changed on the LAN.
			var discovered = await _discoveryService
				.ResolvePeerEndpointAsync(peer.PinnedCertificateSha256, forceRefresh: true, cancellationToken)
				.ConfigureAwait(false);

			if (discovered is null
				|| (string.Equals(discovered.HostAddress, peer.PeerHost, StringComparison.OrdinalIgnoreCase)
					&& discovered.TcpPort == peer.PeerPort))
			{
				throw;
			}

			var fallbackPeer = peer with { PeerHost = discovered.HostAddress, PeerPort = discovered.TcpPort };
			return await _tlsChannel.SendAsync(fallbackPeer, message, cancellationToken).ConfigureAwait(false);
		}
	}

	/// <summary>
	/// Handles an incoming mutually-authenticated LAN sync batch from the paired peer:
	/// checks loop suppression, validates SHA-256 and schema, performs three-way diffing,
	/// quarantines conflicts (INV-2), adapts OS-exclusive widgets, and applies atomically (INV-1, INV-3).
	/// </summary>
	public Task<LanSyncMessage> HandleIncomingBatchAsync(
		LanSyncMessage message,
		CancellationToken cancellationToken = default) =>
		HandleIncomingBatchInternalAsync(message, localPlatformOverride: null, faultHook: null, cancellationToken);

	internal async Task<LanSyncMessage> HandleIncomingBatchInternalAsync(
		LanSyncMessage message,
		string? localPlatformOverride,
		Action<ApplyFaultInjectionPoint>? faultHook,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(message);

		var receivedUtc = _timeProvider.GetUtcNow().ToUniversalTime();
		if (_loopTracker.ShouldSuppressIncomingBatch(_identityStore.PeerId, message.OriginPeerId, message.ManifestSha256))
		{
			return CreateAck(message.BatchId, "suppressed-loop", appliedCount: 0, conflictCount: 0, receivedUtc);
		}

		if (string.IsNullOrWhiteSpace(message.CompressedSnapshotPayloadBase64))
		{
			return CreateAck(message.BatchId, "error", appliedCount: 0, conflictCount: 0, receivedUtc, "Missing snapshot payload.");
		}

		CanonicalSnapshot remoteSnapshot;
		try
		{
			var compressedBytes = Convert.FromBase64String(message.CompressedSnapshotPayloadBase64);
			remoteSnapshot = await CanonicalSnapshotPackager
				.DeserializeAndVerifyCompressedPayloadAsync(compressedBytes, message.ManifestSha256, cancellationToken)
				.ConfigureAwait(false);
		}
		catch (Exception ex) when (ex is FormatException or SnapshotFormatException or SnapshotLeakDetectedException)
		{
			_logger.Warning("Rejected invalid or leaking incoming LAN sync batch {BatchId}: {ErrorType}.", message.BatchId, ex.GetType().Name);
			return CreateAck(message.BatchId, "rejected-invalid", appliedCount: 0, conflictCount: 0, receivedUtc);
		}

		var localPlatform = localPlatformOverride ?? ResolveCurrentPlatformRid();

		try
		{
			var (appliedCount, conflictCount, applyResult) = await _applyCoordinator
				.ExecuteSerializedAsync(
					async ct =>
					{
						// Enforces INV-5 schema check and captures current local syncable state.
						var localSnapshot = await _packager
							.CaptureFromHostAsync(_identityStore.PeerId, reason: "lan-sync-receive", ct)
							.ConfigureAwait(false);

						var baseline = await _conflictStore.LoadBaselineAsync(ct).ConfigureAwait(false);
						var diff = ThreeWaySyncDiffEngine.ComputeDiff(baseline, localSnapshot, remoteSnapshot, receivedUtc);

						// Quarantine every two-sided conflict without overwriting local live files (INV-2).
						foreach (var conflict in diff.Conflicts)
						{
							await _conflictStore.SaveConflictAsync(conflict, ct).ConfigureAwait(false);
						}

						var updatedBaseline = new Dictionary<string, string>(diff.UpdatedBaselineHashes, StringComparer.OrdinalIgnoreCase);
						var changes = new List<StagedFileChange>(diff.RemoteWritesToApply.Count + diff.RemoteDeletesToApply.Count);

						foreach (var remoteItem in diff.RemoteWritesToApply)
						{
							var adaptedBytes = PlatformCompatibilityAdapter.AdaptItemForPlatform(
								remoteItem,
								remoteSnapshot.Manifest.HostPlatform,
								localPlatform);

							changes.Add(StagedFileChange.WriteBytes(remoteItem.RelativePathUnderData, adaptedBytes));
							updatedBaseline[remoteItem.RelativePathUnderData] = Convert.ToHexStringLower(SHA256.HashData(adaptedBytes.Span));
						}

						foreach (var deletePath in diff.RemoteDeletesToApply)
						{
							changes.Add(StagedFileChange.DeleteFile(deletePath));
							updatedBaseline.Remove(deletePath);
						}

						DeckApplyResult? applied = null;
						if (changes.Count > 0)
						{
							var request = new StagedDeckUpdateRequest(
								Changes: changes,
								Reason: $"lan-sync:{message.BatchId}",
								OriginTag: $"lan-peer:{message.OriginPeerId}");

							applied = await _applyCoordinator
								.ApplyDeckUpdateUnlockedAsync(
									request,
									reloadProbeAsync: _ => Task.FromResult(ApplyReloadOutcome.RestartConfirmationRequired),
									faultHook: faultHook,
									simulateProcessCrashOnFault: false,
									cancellationToken: ct)
								.ConfigureAwait(false);
						}

						// Save converged baseline and record resulting local hash in loop suppression tracker (AD-7).
						await _conflictStore
							.SaveBaselineAsync(
								new SyncBaselineState(
									SyncBaselineState.CurrentFormatVersion,
									_timeProvider.GetUtcNow().ToUniversalTime(),
									message.OriginPeerId,
									updatedBaseline),
								ct)
							.ConfigureAwait(false);

						var postApplySnapshot = await _packager
							.CaptureFromHostAsync(_identityStore.PeerId, reason: "lan-sync-post-apply", ct)
							.ConfigureAwait(false);
						_loopTracker.RecordAppliedRemoteBatch(message.OriginPeerId, postApplySnapshot.Manifest.PayloadSha256);

						return (changes.Count, diff.Conflicts.Count, applied);
					},
					cancellationToken)
				.ConfigureAwait(false);

			var openConflicts = await _conflictStore.ListOpenConflictsAsync(cancellationToken).ConfigureAwait(false);
			OnPendingConflictsChanged?.Invoke(openConflicts.Count);

			if (applyResult is not null)
			{
				OnRemoteApplyRestartRequired?.Invoke(applyResult.ApplyId, applyResult.SnapshotId);
			}

			var ackUtc = _timeProvider.GetUtcNow().ToUniversalTime();
			var ackStatus = conflictCount > 0 ? "conflict-preserved" : "applied";

			await _auditLogger
				.RecordLanSyncAsync(
					outcome: ackStatus,
					batchId: message.BatchId,
					originPeerId: message.OriginPeerId,
					manifestSha256: remoteSnapshot.Manifest.PayloadSha256,
					editDetectedUtc: message.SentAtUtc ?? receivedUtc,
					peerAckUtc: ackUtc,
					conflictCount: conflictCount,
					suppressedLoopCount: _loopTracker.SuppressedLoopCount,
					verifiedZeroExclusions: applyResult?.VerifiedZeroExclusions ?? true,
					detail: $"Received LAN sync batch from '{message.OriginPeerId}' (applied={appliedCount}, conflicts={conflictCount}).",
					cancellationToken: cancellationToken)
				.ConfigureAwait(false);

			return CreateAck(message.BatchId, ackStatus, appliedCount, conflictCount, ackUtc);
		}
		catch (HostVersionMismatchException)
		{
			return CreateAck(message.BatchId, "rejected-schema", appliedCount: 0, conflictCount: 0, _timeProvider.GetUtcNow().ToUniversalTime());
		}
	}

	/// <summary>
	/// Explicitly resolves a quarantined conflict by keeping the local version or atomically applying the remote version (INV-2, OKR-2).
	/// </summary>
	public async Task<ConflictResolutionOutcome> ResolveConflictAsync(
		string conflictId,
		ConflictResolutionChoice choice,
		CancellationToken cancellationToken = default)
	{
		var conflict = await _conflictStore.GetConflictAsync(conflictId, cancellationToken).ConfigureAwait(false)
			?? throw new KeyNotFoundException($"Sync conflict '{conflictId}' was not found.");

		DeckApplyResult? applyResult = null;
		string? winningHash;

		if (choice == ConflictResolutionChoice.TakeRemote)
		{
			var change = conflict.RemoteContent is not null
				? StagedFileChange.WriteBytes(conflict.RelativePathUnderData, conflict.RemoteContent)
				: StagedFileChange.DeleteFile(conflict.RelativePathUnderData);

			applyResult = await _hostStateAdapter
				.ApplyDeckUpdateAsync(
					new StagedDeckUpdateRequest(
						Changes: [change],
						Reason: $"resolve-conflict:{conflict.ConflictId}:take-remote",
						OriginTag: $"conflict-resolution:{conflict.RemotePeerId}"),
					reloadProbeAsync: _ => Task.FromResult(ApplyReloadOutcome.RestartConfirmationRequired),
					cancellationToken: cancellationToken)
				.ConfigureAwait(false);

			winningHash = conflict.RemoteSha256;
		}
		else
		{
			winningHash = conflict.LocalSha256;
		}

		// Update common baseline for the resolved path and clear the conflict file.
		var baseline = await _conflictStore.LoadBaselineAsync(cancellationToken).ConfigureAwait(false);
		var updatedHashes = new Dictionary<string, string>(baseline.ItemHashes, StringComparer.OrdinalIgnoreCase);
		if (winningHash is not null)
		{
			updatedHashes[conflict.RelativePathUnderData] = winningHash;
		}
		else
		{
			updatedHashes.Remove(conflict.RelativePathUnderData);
		}

		await _conflictStore
			.SaveBaselineAsync(
				new SyncBaselineState(
					SyncBaselineState.CurrentFormatVersion,
					_timeProvider.GetUtcNow().ToUniversalTime(),
					_identityStore.PeerId,
					updatedHashes),
				cancellationToken)
			.ConfigureAwait(false);

		await _conflictStore.MarkResolvedAsync(conflict.ConflictId, cancellationToken).ConfigureAwait(false);

		var remaining = await _conflictStore.ListOpenConflictsAsync(cancellationToken).ConfigureAwait(false);
		OnPendingConflictsChanged?.Invoke(remaining.Count);

		return new ConflictResolutionOutcome(
			conflict.ConflictId,
			conflict.RelativePathUnderData,
			choice,
			applyResult,
			remaining.Count);
	}

	private LanSyncMessage CreateAck(
		string batchId,
		string status,
		int appliedCount,
		int conflictCount,
		DateTimeOffset peerAckUtc,
		string? detail = null) => new(
			ProtocolVersion: LanSyncMessage.CurrentProtocolVersion,
			MessageType: LanSyncMessage.TypeSyncAck,
			BatchId: batchId,
			OriginPeerId: _identityStore.PeerId,
			OriginPlatform: ResolveCurrentPlatformRid(),
			AckStatus: status,
			ConflictCount: conflictCount,
			AppliedCount: appliedCount,
			PeerAckUtc: peerAckUtc.ToUniversalTime(),
			Detail: detail);

	private static string ResolveCurrentPlatformRid()
	{
		if (OperatingSystem.IsWindows())
		{
			return RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "win-arm64" : "win-x64";
		}

		if (OperatingSystem.IsMacOS())
		{
			return RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "osx-arm64" : "osx-x64";
		}

		return RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "linux-arm64" : "linux-x64";
	}
}
