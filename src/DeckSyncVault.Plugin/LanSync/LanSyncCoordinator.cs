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

public sealed record DestructiveSyncConfirmationRequest(
	string OriginPeerId,
	string BatchId,
	DestructiveChangeSummary Summary);

public sealed record LanPeerPushEntryOutcome(
	string PeerId,
	string AckStatus,
	int AppliedCount,
	int ConflictCount,
	double DurationMs,
	string? ErrorCode = null,
	int PulledCount = 0,
	bool AppliedLive = false);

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
	IReadOnlyList<LanPeerPushEntryOutcome>? PeerOutcomes = null,
	int PulledCount = 0,
	bool AppliedLive = false);

public sealed record ConflictResolutionOutcome(
	string ConflictId,
	string RelativePathUnderData,
	ConflictResolutionChoice Choice,
	DeckApplyResult? ApplyResult,
	int RemainingConflictCount);

public sealed record BatchConflictResolutionOutcome(
	int ResolvedCount,
	ConflictResolutionChoice Choice,
	DeckApplyResult? ApplyResult,
	int RemainingConflictCount);

/// <summary>
/// Orchestrates loop-free bidirectional LAN peer sync over mutual TLS (INV-6, CM-1),
/// three-way diffing, non-destructive additive auto-apply vs. destructive-only user confirmation,
/// explicit conflict quarantine (INV-2, OKR-2), cross-OS widget preservation, and live zero-restart apply
/// exclusively through Macro Deck's official <c>macrodeck-mcp/1</c> local API (INV-1, INV-3, INV-4, INV-5).
/// </summary>
public sealed class LanSyncCoordinator
{
	private readonly HostStateAdapter _hostStateAdapter;
	private readonly CanonicalSnapshotPackager _packager;
	private readonly PeerIdentityStore _identityStore;
	private readonly LanPeerCredentials _peerCredentials;
	private readonly LanPeerTlsChannel _tlsChannel;
	private readonly LanPeerDiscoveryService? _discoveryService;
	private readonly LiveMcpDeckApplier _liveMcpApplier;
	private readonly SyncConflictStore _conflictStore;
	private readonly LoopSuppressionTracker _loopTracker;
	private readonly SyncAuditLogger _auditLogger;
	private readonly TimeProvider _timeProvider;
	private readonly ILogger _logger;

	public LanSyncCoordinator(
		HostStateAdapter hostStateAdapter,
		CanonicalSnapshotPackager packager,
		PeerIdentityStore identityStore,
		LanPeerCredentials peerCredentials,
		LanPeerTlsChannel tlsChannel,
		LiveMcpDeckApplier liveMcpApplier,
		SyncConflictStore conflictStore,
		LoopSuppressionTracker loopTracker,
		SyncAuditLogger auditLogger,
		TimeProvider timeProvider,
		ILogger logger,
		LanPeerDiscoveryService? discoveryService = null)
	{
		_hostStateAdapter = hostStateAdapter ?? throw new ArgumentNullException(nameof(hostStateAdapter));
		_packager = packager ?? throw new ArgumentNullException(nameof(packager));
		_identityStore = identityStore ?? throw new ArgumentNullException(nameof(identityStore));
		_peerCredentials = peerCredentials ?? throw new ArgumentNullException(nameof(peerCredentials));
		_tlsChannel = tlsChannel ?? throw new ArgumentNullException(nameof(tlsChannel));
		_liveMcpApplier = liveMcpApplier ?? throw new ArgumentNullException(nameof(liveMcpApplier));
		_discoveryService = discoveryService;
		_conflictStore = conflictStore ?? throw new ArgumentNullException(nameof(conflictStore));
		_loopTracker = loopTracker ?? throw new ArgumentNullException(nameof(loopTracker));
		_auditLogger = auditLogger ?? throw new ArgumentNullException(nameof(auditLogger));
		_timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
		_logger = (logger ?? throw new ArgumentNullException(nameof(logger))).ForContext<LanSyncCoordinator>();
	}

	/// <summary>
	/// Optional callback invoked when incoming sync creates or resolves quarantined conflicts.
	/// </summary>
	internal Action<int>? OnPendingConflictsChanged { get; set; }

	/// <summary>
	/// Optional callback invoked when an incoming LAN sync finishes so the receiving host can show a visual toast.
	/// Parameters: (originPeerId, appliedCount, conflictCount, appliedLiveWithoutRestart).
	/// </summary>
	internal Func<string, int, int, bool, Task>? OnIncomingSyncCompleted { get; set; }

	/// <summary>
	/// Async confirmation delegate invoked BEFORE applying any Bucket B (destructive or sensitive)
	/// incoming LAN changes (updates to existing profiles/folders/widgets/variables, deletes, or any
	/// create/update/delete on scripts/automations). Returns <see langword="true"/> only when the user
	/// explicitly approves applying Bucket B; otherwise Bucket B is quarantined in <see cref="SyncConflictStore"/>.
	/// </summary>
	internal Func<DestructiveSyncConfirmationRequest, CancellationToken, Task<bool>>? ConfirmDestructiveChangesAsync { get; set; }

	/// <summary>
	/// Optional hook supplied by <see cref="LanRealtimeSyncWatcher"/> to suppress local echo triggers
	/// while a remote batch is being applied locally.
	/// </summary>
	internal Func<IDisposable>? BeginRemoteApplySuppression { get; set; }

	/// <summary>
	/// Captures the local Macro Deck state via <c>macrodeck-mcp/1</c> and pushes it to all paired LAN peers
	/// over mutual TLS, suppressing echo loops (CM-1) and recording OKR-1 latency telemetry.
	/// </summary>
	public Task<LanPushSyncOutcome> PushSyncToPeerAsync(
		DateTimeOffset? editDetectedUtc = null,
		CancellationToken cancellationToken = default) =>
		PushSyncToAllPeersAsync(targetPeerId: null, editDetectedUtc, cancellationToken);

	/// <summary>
	/// Captures the local Macro Deck state once and pushes it to every configured LAN peer (or a single
	/// named peer when <paramref name="targetPeerId"/> is supplied).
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
		var totalPulled = 0;
		var totalConflicts = 0;
		var allConvergedCleanly = true;
		var allSuppressed = true;
		var anyAppliedLive = false;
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

				var pulledFromPeer = 0;
				var pulledLive = false;
				if (!string.IsNullOrWhiteSpace(ack.CompressedSnapshotPayloadBase64)
					&& !string.Equals(ack.ManifestSha256, localSnapshot.Manifest.PayloadSha256, StringComparison.OrdinalIgnoreCase))
				{
					var pullResult = await ApplyReturnedPeerSnapshotAsync(
						ack,
						quarantineConflicts: ack.ConflictCount == 0,
						cancellationToken).ConfigureAwait(false);
					pulledFromPeer = pullResult.AppliedCount;
					pulledLive = pullResult.AppliedLive;
					totalPulled += pulledFromPeer;
					totalConflicts += pullResult.ConflictCount;
					if (pulledLive)
					{
						anyAppliedLive = true;
					}

					if (pullResult.ConflictCount > 0)
					{
						allConvergedCleanly = false;
					}
				}

				if ((!string.Equals(ackStatus, "applied", StringComparison.OrdinalIgnoreCase)
						&& !string.Equals(ackStatus, "applied-live", StringComparison.OrdinalIgnoreCase))
					|| ack.ConflictCount > 0)
				{
					allConvergedCleanly = false;
				}

				if (string.Equals(ackStatus, "applied-live", StringComparison.OrdinalIgnoreCase))
				{
					anyAppliedLive = true;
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
					DurationMs: peerDurationMs,
					PulledCount: pulledFromPeer,
					AppliedLive: pulledLive || string.Equals(ackStatus, "applied-live", StringComparison.OrdinalIgnoreCase)));
			}
			catch (LanPeerTransportException ex)
			{
				allConvergedCleanly = false;
				allSuppressed = false;
				firstError ??= ex;
				if (string.Equals(ex.ErrorCode, "peer-auth-failed", StringComparison.Ordinal)
					|| string.Equals(ex.ErrorCode, "peer-blocked", StringComparison.Ordinal))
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
							? (anyAppliedLive ? "applied-live" : "applied")
							: "no-op";

		var durationMs = Math.Max(0, (latestAckUtc - detectedUtc).TotalMilliseconds);

		if (allConvergedCleanly && succeededCount == targetPeers.Count && totalConflicts == 0)
		{
			var convergedSnapshot = totalPulled > 0
				? await _packager.CaptureFromHostAsync(_identityStore.PeerId, reason: "lan-sync-post-bidirectional", cancellationToken).ConfigureAwait(false)
				: localSnapshot;

			var baselineHashes = convergedSnapshot.Items.ToDictionary(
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
				detail: $"Bidirectional LAN sync with {succeededCount}/{targetPeers.Count} peer(s) [{peerSummary}] (sent={totalApplied}, pulled={totalPulled}, conflicts={totalConflicts}, live={anyAppliedLive}).",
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
			PeerOutcomes: perPeerResults,
			PulledCount: totalPulled,
			AppliedLive: anyAppliedLive);
	}

	/// <summary>
	/// Handles an incoming mutually-authenticated LAN sync batch from a paired peer:
	/// checks loop suppression, verifies SHA-256 and exclusions, performs three-way diffing,
	/// auto-applies Bucket A (additive) live via <c>macrodeck-mcp/1</c>, prompts user confirmation
	/// before applying Bucket B (destructive/sensitive) or quarantines declined items in <see cref="SyncConflictStore"/>.
	/// </summary>
	public Task<LanSyncMessage> HandleIncomingBatchAsync(
		LanSyncMessage message,
		CancellationToken cancellationToken = default) =>
		HandleIncomingBatchInternalAsync(message, localPlatformOverride: null, cancellationToken);

	internal async Task<LanSyncMessage> HandleIncomingBatchInternalAsync(
		LanSyncMessage message,
		string? localPlatformOverride,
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
			var mergeOutcome = await MergeRemoteSnapshotLocallyAsync(
				remoteSnapshot: remoteSnapshot,
				batchId: message.BatchId,
				originPeerId: message.OriginPeerId,
				receivedUtc: receivedUtc,
				localPlatform: localPlatform,
				quarantineConflicts: true,
				cancellationToken: cancellationToken).ConfigureAwait(false);

			var openConflicts = await _conflictStore.ListOpenConflictsAsync(cancellationToken).ConfigureAwait(false);
			OnPendingConflictsChanged?.Invoke(openConflicts.Count);

			var ackUtc = _timeProvider.GetUtcNow().ToUniversalTime();
			var ackStatus = mergeOutcome.ConflictCount > 0
				? "conflict-preserved"
				: mergeOutcome.AppliedCount > 0
					? "applied-live"
					: "applied";

			await _auditLogger
				.RecordLanSyncAsync(
					outcome: ackStatus,
					batchId: message.BatchId,
					originPeerId: message.OriginPeerId,
					manifestSha256: remoteSnapshot.Manifest.PayloadSha256,
					editDetectedUtc: message.SentAtUtc ?? receivedUtc,
					peerAckUtc: ackUtc,
					conflictCount: mergeOutcome.ConflictCount,
					suppressedLoopCount: _loopTracker.SuppressedLoopCount,
					verifiedZeroExclusions: true,
					detail: $"Received LAN sync batch from '{message.OriginPeerId}' via local API (applied={mergeOutcome.AppliedCount}, conflicts={mergeOutcome.ConflictCount}, live=true).",
					cancellationToken: cancellationToken)
				.ConfigureAwait(false);

			if (OnIncomingSyncCompleted is not null && (mergeOutcome.AppliedCount > 0 || mergeOutcome.ConflictCount > 0))
			{
				try
				{
					await OnIncomingSyncCompleted(
						message.OriginPeerId,
						mergeOutcome.AppliedCount,
						mergeOutcome.ConflictCount,
						true).ConfigureAwait(false);
				}
				catch (Exception ex) when (ex is not OperationCanceledException)
				{
					_logger.Debug("Incoming sync toast notification callback skipped ({ErrorType}).", ex.GetType().Name);
				}
			}

			// Bidirectional sync: if this machine holds additional/divergent state after merge,
			// return our converged snapshot in the ACK so the initiator merges our entities in the same exchange.
			string? returnPayloadBase64 = null;
			string? returnManifestSha256 = null;
			if (!string.Equals(mergeOutcome.PostApplySnapshot.Manifest.PayloadSha256, remoteSnapshot.Manifest.PayloadSha256, StringComparison.OrdinalIgnoreCase))
			{
				var returnCompressed = CanonicalSnapshotPackager.SerializeCompressedPayload(mergeOutcome.PostApplySnapshot);
				returnPayloadBase64 = Convert.ToBase64String(returnCompressed);
				returnManifestSha256 = mergeOutcome.PostApplySnapshot.Manifest.PayloadSha256;
			}

			return CreateAck(
				message.BatchId,
				ackStatus,
				mergeOutcome.AppliedCount,
				mergeOutcome.ConflictCount,
				ackUtc,
				returnManifestSha256: returnManifestSha256,
				returnCompressedPayloadBase64: returnPayloadBase64);
		}
		catch (HostVersionMismatchException)
		{
			return CreateAck(message.BatchId, "rejected-schema", appliedCount: 0, conflictCount: 0, _timeProvider.GetUtcNow().ToUniversalTime());
		}
		catch (HostApiNotConfiguredException)
		{
			return CreateAck(message.BatchId, "local-api-not-configured", appliedCount: 0, conflictCount: 0, _timeProvider.GetUtcNow().ToUniversalTime());
		}
		catch (HostApiUnavailableException)
		{
			return CreateAck(message.BatchId, "local-api-unavailable", appliedCount: 0, conflictCount: 0, _timeProvider.GetUtcNow().ToUniversalTime());
		}
	}

	/// <summary>
	/// Explicitly resolves a quarantined conflict by keeping the local version or applying the remote version
	/// live via <c>macrodeck-mcp/1</c> with pre-change rollback protection (INV-2, OKR-2).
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
			applyResult = await ApplyQuarantinedRemoteConflictsAsync([conflict], $"resolve-conflict:{conflict.ConflictId}:take-remote", cancellationToken)
				.ConfigureAwait(false);

			var postLocal = await _packager.CaptureFromHostAsync(_identityStore.PeerId, reason: "resolve-conflict-post", cancellationToken).ConfigureAwait(false);
			var postItem = postLocal.Items.FirstOrDefault(i => string.Equals(i.RelativePathUnderData, conflict.RelativePathUnderData, StringComparison.OrdinalIgnoreCase));
			winningHash = postItem?.Sha256 ?? conflict.RemoteSha256;
		}
		else
		{
			winningHash = conflict.LocalSha256;
		}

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

	/// <summary>
	/// Resolves all open quarantined sync conflicts in one batch live via <c>macrodeck-mcp/1</c> (INV-1, INV-2, INV-3).
	/// </summary>
	public async Task<BatchConflictResolutionOutcome> ResolveAllConflictsAsync(
		ConflictResolutionChoice choice,
		CancellationToken cancellationToken = default)
	{
		var openConflicts = await _conflictStore.ListOpenConflictsAsync(cancellationToken).ConfigureAwait(false);
		if (openConflicts.Count == 0)
		{
			return new BatchConflictResolutionOutcome(0, choice, null, 0);
		}

		DeckApplyResult? applyResult = null;
		var baseline = await _conflictStore.LoadBaselineAsync(cancellationToken).ConfigureAwait(false);
		var updatedHashes = new Dictionary<string, string>(baseline.ItemHashes, StringComparer.OrdinalIgnoreCase);

		if (choice == ConflictResolutionChoice.TakeRemote)
		{
			applyResult = await ApplyQuarantinedRemoteConflictsAsync(openConflicts, "resolve-all-conflicts:take-remote", cancellationToken)
				.ConfigureAwait(false);

			var postLocal = await _packager.CaptureFromHostAsync(_identityStore.PeerId, reason: "resolve-all-post", cancellationToken).ConfigureAwait(false);
			var postMap = postLocal.Items.ToDictionary(static i => i.RelativePathUnderData, static i => i.Sha256, StringComparer.OrdinalIgnoreCase);

			foreach (var conflict in openConflicts)
			{
				if (postMap.TryGetValue(conflict.RelativePathUnderData, out var postSha))
				{
					updatedHashes[conflict.RelativePathUnderData] = postSha;
				}
				else if (conflict.RemoteSha256 is not null)
				{
					updatedHashes[conflict.RelativePathUnderData] = conflict.RemoteSha256;
				}
				else
				{
					updatedHashes.Remove(conflict.RelativePathUnderData);
				}
			}
		}
		else
		{
			foreach (var conflict in openConflicts)
			{
				if (conflict.LocalSha256 is not null)
				{
					updatedHashes[conflict.RelativePathUnderData] = conflict.LocalSha256;
				}
				else
				{
					updatedHashes.Remove(conflict.RelativePathUnderData);
				}
			}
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

		foreach (var conflict in openConflicts)
		{
			await _conflictStore.MarkResolvedAsync(conflict.ConflictId, cancellationToken).ConfigureAwait(false);
		}

		var remaining = await _conflictStore.ListOpenConflictsAsync(cancellationToken).ConfigureAwait(false);
		OnPendingConflictsChanged?.Invoke(remaining.Count);

		return new BatchConflictResolutionOutcome(
			openConflicts.Count,
			choice,
			applyResult,
			remaining.Count);
	}

	private Task<DeckApplyResult> ApplyQuarantinedRemoteConflictsAsync(
		IReadOnlyList<SyncConflictItem> conflicts,
		string reason,
		CancellationToken cancellationToken) =>
		_hostStateAdapter.ExecuteSerializedAsync(
			async ct =>
			{
				using var _ = BeginRemoteApplySuppression?.Invoke();

				var startedUtc = _timeProvider.GetUtcNow().ToUniversalTime();
				var applyId = $"conflict-{Guid.NewGuid().ToString("N")[..10]}";
				var (preSnapshot, _) = await _hostStateAdapter.CreatePreChangeSnapshotUnlockedAsync(reason, ct).ConfigureAwait(false);

				var itemsToWrite = new List<CanonicalSnapshotItem>();
				var pathsToDelete = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

				foreach (var conflict in conflicts)
				{
					if (conflict.RemoteContent is not null)
					{
						var sha = conflict.RemoteSha256 ?? Convert.ToHexStringLower(SHA256.HashData(conflict.RemoteContent));
						itemsToWrite.Add(new CanonicalSnapshotItem(conflict.RelativePathUnderData, conflict.RemoteContent, sha, conflict.RemoteContent.LongLength));
					}
					else
					{
						pathsToDelete.Add(conflict.RelativePathUnderData);
					}
				}

				var batchResult = await _liveMcpApplier
					.ApplyApprovedItemsAsync(itemsToWrite, pathsToDelete, ct)
					.ConfigureAwait(false);

				var verifiedUtc = _timeProvider.GetUtcNow().ToUniversalTime();
				var durationMs = Math.Max(0, (verifiedUtc - startedUtc).TotalMilliseconds);

				var auditWrite = await _auditLogger
					.RecordApplyAsync(
						applyId: applyId,
						snapshotId: preSnapshot.SnapshotId,
						outcome: "succeeded",
						applyStartedUtc: startedUtc,
						applyVerifiedUtc: verifiedUtc,
						durationMs: durationMs,
						reloadOutcome: ApplyReloadOutcome.LiveReloaded,
						verifiedZeroExclusions: true,
						detail: $"Resolved {conflicts.Count} conflict(s) live via local API ({batchResult.AppliedCount} changes).",
						cancellationToken: ct)
					.ConfigureAwait(false);

				return new DeckApplyResult(
					ApplyId: applyId,
					SnapshotId: preSnapshot.SnapshotId,
					SnapshotDirectory: preSnapshot.SnapshotDirectory,
					AppliedRelativePaths: conflicts.Select(static c => c.RelativePathUnderData).ToArray(),
					BatchIds: batchResult.BatchIds,
					ApplyStartedUtc: startedUtc,
					ApplyVerifiedUtc: verifiedUtc,
					DurationMs: durationMs,
					ReloadOutcome: ApplyReloadOutcome.LiveReloaded,
					VerifiedZeroExclusions: true,
					AuditPersisted: auditWrite.Persisted,
					AuditErrorMessage: auditWrite.ErrorMessage);
			},
			cancellationToken);

	private sealed record LocalMergeOutcome(
		int AppliedCount,
		int ConflictCount,
		bool AppliedLiveWithoutRestart,
		CanonicalSnapshot PostApplySnapshot);

	private async Task<(int AppliedCount, int ConflictCount, bool AppliedLive)> ApplyReturnedPeerSnapshotAsync(
		LanSyncMessage ack,
		bool quarantineConflicts,
		CancellationToken cancellationToken)
	{
		CanonicalSnapshot returnedSnapshot;
		try
		{
			var compressed = Convert.FromBase64String(ack.CompressedSnapshotPayloadBase64!);
			returnedSnapshot = await CanonicalSnapshotPackager
				.DeserializeAndVerifyCompressedPayloadAsync(compressed, ack.ManifestSha256, cancellationToken)
				.ConfigureAwait(false);
		}
		catch (Exception ex) when (ex is FormatException or SnapshotFormatException or SnapshotLeakDetectedException)
		{
			_logger.Warning("Ignored invalid returned bidirectional payload from peer {PeerId} ({ErrorType}).", ack.OriginPeerId, ex.GetType().Name);
			return (0, 0, false);
		}

		var mergeOutcome = await MergeRemoteSnapshotLocallyAsync(
			remoteSnapshot: returnedSnapshot,
			batchId: $"{ack.BatchId}-pull",
			originPeerId: ack.OriginPeerId,
			receivedUtc: _timeProvider.GetUtcNow().ToUniversalTime(),
			localPlatform: ResolveCurrentPlatformRid(),
			quarantineConflicts: quarantineConflicts,
			cancellationToken: cancellationToken).ConfigureAwait(false);

		var openConflicts = await _conflictStore.ListOpenConflictsAsync(cancellationToken).ConfigureAwait(false);
		OnPendingConflictsChanged?.Invoke(openConflicts.Count);

		return (mergeOutcome.AppliedCount, mergeOutcome.ConflictCount, mergeOutcome.AppliedLiveWithoutRestart);
	}

	private Task<LocalMergeOutcome> MergeRemoteSnapshotLocallyAsync(
		CanonicalSnapshot remoteSnapshot,
		string batchId,
		string originPeerId,
		DateTimeOffset receivedUtc,
		string localPlatform,
		bool quarantineConflicts,
		CancellationToken cancellationToken) =>
		_hostStateAdapter.ExecuteSerializedAsync(
			async ct =>
			{
				using var _ = BeginRemoteApplySuppression?.Invoke();

				var localSnapshot = await _packager
					.CaptureFromHostAsync(_identityStore.PeerId, reason: "lan-sync-receive", ct)
					.ConfigureAwait(false);

				var localByPath = localSnapshot.Items.ToDictionary(
					static i => i.RelativePathUnderData,
					StringComparer.OrdinalIgnoreCase);

				var remoteByPath = remoteSnapshot.Items.ToDictionary(
					static i => i.RelativePathUnderData,
					StringComparer.OrdinalIgnoreCase);

				var baseline = await _conflictStore.LoadBaselineAsync(ct).ConfigureAwait(false);
				var diff = ThreeWaySyncDiffEngine.ComputeDiff(baseline, localSnapshot, remoteSnapshot, receivedUtc);

				var recordedConflictCount = 0;
				var conflictPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
				var remoteItemsToMerge = new List<CanonicalSnapshotItem>(diff.RemoteWritesToApply);

				foreach (var conflict in diff.Conflicts)
				{
					// Profiles are composite containers (folders + widgets). Merge them semantically via PlanMergeAsync
					// so additive buttons on different cells converge without false conflicts from server-generated IDs,
					// while destructive edits still trigger confirmation or quarantine.
					if (conflict.RelativePathUnderData.StartsWith("profiles/", StringComparison.OrdinalIgnoreCase)
						&& remoteByPath.TryGetValue(conflict.RelativePathUnderData, out var remoteProfileItem))
					{
						remoteItemsToMerge.Add(remoteProfileItem);
						continue;
					}

					conflictPaths.Add(conflict.RelativePathUnderData);
					if (quarantineConflicts)
					{
						await _conflictStore.SaveConflictAsync(conflict, ct).ConfigureAwait(false);
						recordedConflictCount++;
					}
				}

				var updatedBaseline = new Dictionary<string, string>(baseline.ItemHashes, StringComparer.OrdinalIgnoreCase);

				var adaptedRemoteItems = new List<CanonicalSnapshotItem>(remoteItemsToMerge.Count);
				foreach (var remoteItem in remoteItemsToMerge)
				{
					if (!HostExclusionPolicy.IsSyncableDataRelativePath(remoteItem.RelativePathUnderData))
					{
						continue;
					}

					var adaptedBytes = PlatformCompatibilityAdapter.AdaptItemForPlatform(
						remoteItem,
						remoteSnapshot.Manifest.HostPlatform,
						localPlatform);
					var adaptedSha = Convert.ToHexStringLower(SHA256.HashData(adaptedBytes.Span));
					adaptedRemoteItems.Add(remoteItem with { Content = adaptedBytes, Sha256 = adaptedSha, SizeBytes = adaptedBytes.Length });
				}

				var deletedPathSet = diff.RemoteDeletesToApply
					.Where(HostExclusionPolicy.IsSyncableDataRelativePath)
					.ToHashSet(StringComparer.OrdinalIgnoreCase);

				var plan = await _liveMcpApplier
					.PlanMergeAsync(
						adaptedRemoteItems,
						includeDeletes: deletedPathSet.Count > 0,
						deletedPaths: deletedPathSet,
						cancellationToken: ct)
					.ConfigureAwait(false);

				var totalApplied = 0;
				var snapshotCaptured = false;

				async Task EnsurePreChangeSnapshotAsync()
				{
					if (!snapshotCaptured)
					{
						await _hostStateAdapter
							.CreatePreChangeSnapshotUnlockedAsync($"lan-sync-live:{batchId}", ct)
							.ConfigureAwait(false);
						snapshotCaptured = true;
					}
				}

				// Bucket A: Pure additive changes (new profile/folder/widget in free cell/global variable) -> apply automatically without prompting!
				if (plan.HasAdditiveChanges)
				{
					await EnsurePreChangeSnapshotAsync().ConfigureAwait(false);
					var addResult = await _liveMcpApplier
						.ApplyChangeListAsync(plan.AdditiveChanges, ct)
						.ConfigureAwait(false);
					totalApplied += addResult.AppliedCount;
				}

				// Bucket B: Destructive or sensitive changes (updates to existing entities, deletes, any script/automation change) -> require explicit confirmation!
				var declinedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
				if (plan.HasDestructiveChanges)
				{
					var approved = false;
					if (ConfirmDestructiveChangesAsync is not null)
					{
						try
						{
							approved = await ConfirmDestructiveChangesAsync(
								new DestructiveSyncConfirmationRequest(originPeerId, batchId, plan.Summary),
								ct).ConfigureAwait(false);
						}
						catch (OperationCanceledException) when (ct.IsCancellationRequested)
						{
							throw;
						}
						catch (Exception ex)
						{
							_logger.Warning("Destructive LAN sync confirmation failed ({ErrorType}); quarantining changes safely.", ex.GetType().Name);
							approved = false;
						}
					}

					if (approved)
					{
						await EnsurePreChangeSnapshotAsync().ConfigureAwait(false);
						var destResult = await _liveMcpApplier
							.ApplyChangeListAsync(plan.DestructiveOrSensitiveChanges, ct)
							.ConfigureAwait(false);
						totalApplied += destResult.AppliedCount;
					}
					else
					{
						// User clicked Keep, dismissed, timed out, or UI unavailable -> do NOT apply Bucket B; quarantine for explicit resolution!
						foreach (var pendingItem in plan.DestructiveItemsForQuarantine)
						{
							declinedPaths.Add(pendingItem.RelativePathUnderData);
							localByPath.TryGetValue(pendingItem.RelativePathUnderData, out var localItem);
							baseline.ItemHashes.TryGetValue(pendingItem.RelativePathUnderData, out var baseSha);

							var conflictId = $"confirm-{receivedUtc:yyyyMMddTHHmmssZ}-{Guid.NewGuid().ToString("N")[..8]}";
							await _conflictStore.SaveConflictAsync(
								new SyncConflictItem(
									ConflictId: conflictId,
									RelativePathUnderData: pendingItem.RelativePathUnderData,
									DetectedAtUtc: receivedUtc,
									LocalPeerId: _identityStore.PeerId,
									RemotePeerId: originPeerId,
									BaselineSha256: baseSha,
									LocalSha256: localItem?.Sha256,
									LocalContent: localItem?.Content.ToArray(),
									RemoteSha256: pendingItem.Sha256,
									RemoteContent: pendingItem.Content.ToArray()),
								ct).ConfigureAwait(false);
							recordedConflictCount++;
						}

						foreach (var pendingDeletePath in plan.DestructiveDeletesForQuarantine)
						{
							declinedPaths.Add(pendingDeletePath);
							localByPath.TryGetValue(pendingDeletePath, out var localItem);
							baseline.ItemHashes.TryGetValue(pendingDeletePath, out var baseSha);

							var conflictId = $"confirm-del-{receivedUtc:yyyyMMddTHHmmssZ}-{Guid.NewGuid().ToString("N")[..8]}";
							await _conflictStore.SaveConflictAsync(
								new SyncConflictItem(
									ConflictId: conflictId,
									RelativePathUnderData: pendingDeletePath,
									DetectedAtUtc: receivedUtc,
									LocalPeerId: _identityStore.PeerId,
									RemotePeerId: originPeerId,
									BaselineSha256: baseSha,
									LocalSha256: localItem?.Sha256,
									LocalContent: localItem?.Content.ToArray(),
									RemoteSha256: null,
									RemoteContent: null),
								ct).ConfigureAwait(false);
							recordedConflictCount++;
						}
					}
				}

				// Re-capture post-apply live state and update baseline for converged items (never advancing declined items).
				var postApplySnapshot = await _packager
					.CaptureFromHostAsync(_identityStore.PeerId, reason: "lan-sync-post-apply", ct)
					.ConfigureAwait(false);

				foreach (var postItem in postApplySnapshot.Items)
				{
					if (declinedPaths.Contains(postItem.RelativePathUnderData)
						|| conflictPaths.Contains(postItem.RelativePathUnderData))
					{
						if (baseline.ItemHashes.TryGetValue(postItem.RelativePathUnderData, out var prevBase))
						{
							updatedBaseline[postItem.RelativePathUnderData] = prevBase;
						}
						else
						{
							updatedBaseline.Remove(postItem.RelativePathUnderData);
						}

						continue;
					}

					updatedBaseline[postItem.RelativePathUnderData] = postItem.Sha256;
				}

				foreach (var delPath in deletedPathSet)
				{
					if (!declinedPaths.Contains(delPath))
					{
						updatedBaseline.Remove(delPath);
					}
					else if (baseline.ItemHashes.TryGetValue(delPath, out var prevBase))
					{
						updatedBaseline[delPath] = prevBase;
					}
				}

				await _conflictStore
					.SaveBaselineAsync(
						new SyncBaselineState(
							SyncBaselineState.CurrentFormatVersion,
							_timeProvider.GetUtcNow().ToUniversalTime(),
							originPeerId,
							updatedBaseline),
						ct)
					.ConfigureAwait(false);

				_loopTracker.RecordAppliedRemoteBatch(originPeerId, postApplySnapshot.Manifest.PayloadSha256);

				return new LocalMergeOutcome(totalApplied, recordedConflictCount, AppliedLiveWithoutRestart: true, postApplySnapshot);
			},
			cancellationToken);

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

	private LanSyncMessage CreateAck(
		string batchId,
		string status,
		int appliedCount,
		int conflictCount,
		DateTimeOffset peerAckUtc,
		string? detail = null,
		string? returnManifestSha256 = null,
		string? returnCompressedPayloadBase64 = null) => new(
			ProtocolVersion: LanSyncMessage.CurrentProtocolVersion,
			MessageType: LanSyncMessage.TypeSyncAck,
			BatchId: batchId,
			OriginPeerId: _identityStore.PeerId,
			OriginPlatform: ResolveCurrentPlatformRid(),
			ManifestSha256: returnManifestSha256,
			CompressedSnapshotPayloadBase64: returnCompressedPayloadBase64,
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
