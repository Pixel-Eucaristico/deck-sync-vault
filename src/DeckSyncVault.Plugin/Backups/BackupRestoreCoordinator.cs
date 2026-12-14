using DeckSyncVault.Plugin.HostStorage;
using DeckSyncVault.Plugin.Snapshots;
using Serilog;

namespace DeckSyncVault.Plugin.Backups;

/// <summary>
/// Result of restoring an encrypted off-machine snapshot live onto the running Macro Deck host (E02-REQ-07..09, OKR-3).
/// </summary>
public sealed record BackupRestoreOutcome(
	BackupSnapshotDescriptor Descriptor,
	DeckApplyResult? ApplyResult,
	AuditWriteResult AuditWrite,
	int RestoredItemCount,
	int DeletedStaleItemCount,
	bool IntegrityVerified,
	DateTimeOffset RestoreStartUtc,
	DateTimeOffset RestoreVerifiedUtc,
	double DurationMs);

/// <summary>
/// Coordinates off-machine snapshot listing, verified AES-256-GCM decryption and SHA-256 integrity checks (INV-4, INV-7),
/// pre-restore snapshot and zero-restart live apply through <c>macrodeck-mcp/1</c> (INV-1, INV-3, INV-5),
/// and OKR-3 restore timing telemetry. Reusable across GitHub (E02) and Google Drive (E03).
/// </summary>
public sealed class BackupRestoreCoordinator
{
	private readonly IBackupStoreProvider _backupStore;
	private readonly HostStateAdapter _hostStateAdapter;
	private readonly GitHubBackupCredentials _credentials;
	private readonly SyncAuditLogger _auditLogger;
	private readonly TimeProvider _timeProvider;
	private readonly ILogger _logger;

	public BackupRestoreCoordinator(
		IBackupStoreProvider backupStore,
		HostStateAdapter hostStateAdapter,
		GitHubBackupCredentials credentials,
		SyncAuditLogger auditLogger,
		TimeProvider timeProvider,
		ILogger logger)
	{
		_backupStore = backupStore ?? throw new ArgumentNullException(nameof(backupStore));
		_hostStateAdapter = hostStateAdapter ?? throw new ArgumentNullException(nameof(hostStateAdapter));
		_credentials = credentials ?? throw new ArgumentNullException(nameof(credentials));
		_auditLogger = auditLogger ?? throw new ArgumentNullException(nameof(auditLogger));
		_timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
		_logger = (logger ?? throw new ArgumentNullException(nameof(logger))).ForContext<BackupRestoreCoordinator>();
	}

	/// <summary>
	/// Lists available encrypted snapshots in the specified off-machine store, sorted newest-first by UTC date.
	/// </summary>
	public static Task<IReadOnlyList<BackupSnapshotDescriptor>> ListAvailableSnapshotsAsync(
		IBackupStoreProvider provider,
		CancellationToken cancellationToken = default)
	{
		ArgumentNullException.ThrowIfNull(provider);
		return provider.ListSnapshotsAsync(cancellationToken);
	}

	/// <summary>
	/// Lists available encrypted snapshots in the default off-machine store, sorted newest-first by UTC date.
	/// </summary>
	public Task<IReadOnlyList<BackupSnapshotDescriptor>> ListAvailableSnapshotsAsync(
		CancellationToken cancellationToken = default) =>
		_backupStore.ListSnapshotsAsync(cancellationToken);

	/// <summary>
	/// Downloads, decrypts, verifies, and live-restores the selected snapshot from the default store.
	/// </summary>
	public Task<BackupRestoreOutcome> RestoreSnapshotAsync(
		string? snapshotId = null,
		string? recoveryKeyOverride = null,
		CancellationToken cancellationToken = default) =>
		RestoreFromProviderAsync(
			_backupStore,
			_credentials.Current?.OwnerRecoveryKey,
			snapshotId,
			recoveryKeyOverride,
			cancellationToken);

	/// <summary>
	/// Downloads, decrypts, verifies, and live-restores the selected snapshot from any <see cref="IBackupStoreProvider"/>
	/// (reused by both E02 GitHub and E03 Google Drive) exclusively via <c>macrodeck-mcp/1</c> with zero restart.
	/// </summary>
	public async Task<BackupRestoreOutcome> RestoreFromProviderAsync(
		IBackupStoreProvider provider,
		string? defaultRecoveryKey,
		string? snapshotId = null,
		string? recoveryKeyOverride = null,
		CancellationToken cancellationToken = default)
	{
		ArgumentNullException.ThrowIfNull(provider);
		var restoreStartUtc = _timeProvider.GetUtcNow().ToUniversalTime();
		var recoveryKey = !string.IsNullOrWhiteSpace(recoveryKeyOverride)
			? recoveryKeyOverride.Trim()
			: defaultRecoveryKey;

		if (string.IsNullOrWhiteSpace(recoveryKey))
		{
			await _auditLogger
				.RecordBackupRestoreAsync(
					providerId: provider.ProviderId,
					snapshotId: snapshotId,
					hostSchemaVersion: null,
					outcome: "failed",
					restoreStartUtc: restoreStartUtc,
					restoreVerifiedUtc: _timeProvider.GetUtcNow().ToUniversalTime(),
					restoredItemCount: 0,
					integrityVerified: false,
					verifiedZeroExclusions: true,
					rollbackOutcome: "not-needed",
					detail: $"Restore aborted: {provider.ProviderId} backup is not configured.",
					cancellationToken: CancellationToken.None)
				.ConfigureAwait(false);

			throw new BackupStoreException(provider.ProviderId, "not-configured", $"Backup provider '{provider.ProviderId}' is not configured.");
		}

		string? resolvedSnapshotId = string.IsNullOrWhiteSpace(snapshotId) ? null : snapshotId.Trim();
		string? resolvedContractVersion = null;

		try
		{
			// Step 1: Validate local macrodeck-mcp/1 API connectivity & contract before downloading anything (INV-5).
			var initialInspection = await _hostStateAdapter.InspectHostAsync(cancellationToken).ConfigureAwait(false);
			resolvedContractVersion = initialInspection.ContractVersion;

			// Step 2: Resolve target snapshot descriptor from newest-first remote listing (E02-REQ-07, E03-REQ-04).
			var available = await provider.ListSnapshotsAsync(cancellationToken).ConfigureAwait(false);
			if (available.Count == 0)
			{
				throw new BackupStoreException(
					provider.ProviderId,
					"snapshot-not-found",
					"No encrypted snapshots were found in the remote backup store.");
			}

			var descriptor = resolvedSnapshotId is null
				? available[0]
				: available.FirstOrDefault(d => string.Equals(d.SnapshotId, resolvedSnapshotId, StringComparison.OrdinalIgnoreCase))
					?? throw new BackupStoreException(
						provider.ProviderId,
						"snapshot-not-found",
						$"Snapshot '{resolvedSnapshotId}' was not found in the remote backup store.");

			resolvedSnapshotId = descriptor.SnapshotId;

			// Step 3: Download, authenticate, decrypt, and verify every item's SHA-256 and INV-4 exclusions BEFORE applying.
			var rawEnvelopeBytes = await provider.DownloadSnapshotAsync(descriptor, cancellationToken).ConfigureAwait(false);
			var envelope = SnapshotEnvelopeCipher.DeserializeEnvelope(rawEnvelopeBytes.Span);

			if (!string.Equals(envelope.SnapshotId, descriptor.SnapshotId, StringComparison.Ordinal)
				|| !string.Equals(envelope.PayloadSha256, descriptor.PayloadSha256, StringComparison.OrdinalIgnoreCase))
			{
				throw new SnapshotFormatException(
					$"Downloaded envelope metadata for '{descriptor.SnapshotId}' does not match its listing descriptor.");
			}

			var verifiedSnapshot = await SnapshotEnvelopeCipher
				.OpenAsync(envelope, recoveryKey, cancellationToken)
				.ConfigureAwait(false);

			// Step 4: Capture pre-change snapshot and apply verified snapshot live via macrodeck-mcp/1 under serialization lock.
			var (applyResult, deletedStaleCount) = await _hostStateAdapter
				.ExecuteSerializedAsync(
					async ct =>
					{
						var applied = await _hostStateAdapter
							.ApplyRestoreItemsUnlockedAsync(
								verifiedSnapshot.Items,
								reason: $"restore:{descriptor.SnapshotId}",
								ct)
							.ConfigureAwait(false);

						// Step 5: Verify live host API state is readable and healthy post-restore.
						_ = await _hostStateAdapter.InspectHostAsync(ct).ConfigureAwait(false);
						return applied;
					},
					cancellationToken)
				.ConfigureAwait(false);

			var restoreVerifiedUtc = _timeProvider.GetUtcNow().ToUniversalTime();
			var durationMs = Math.Max(0, (restoreVerifiedUtc - restoreStartUtc).TotalMilliseconds);

			var auditWrite = await _auditLogger
				.RecordBackupRestoreAsync(
					providerId: provider.ProviderId,
					snapshotId: descriptor.SnapshotId,
					hostSchemaVersion: resolvedContractVersion,
					outcome: "succeeded",
					restoreStartUtc: restoreStartUtc,
					restoreVerifiedUtc: restoreVerifiedUtc,
					restoredItemCount: verifiedSnapshot.Items.Count,
					integrityVerified: true,
					verifiedZeroExclusions: applyResult.VerifiedZeroExclusions,
					rollbackOutcome: "not-needed",
					detail: $"Restored {verifiedSnapshot.Items.Count} verified live entities ({deletedStaleCount} stale removed) from {descriptor.OriginHostId}.",
					cancellationToken: cancellationToken)
				.ConfigureAwait(false);

			_logger.Information(
				"Restored verified snapshot {SnapshotId} live from {ProviderId} ({ItemCount} items, {StaleCount} stale removed, {DurationMs} ms).",
				descriptor.SnapshotId,
				provider.ProviderId,
				verifiedSnapshot.Items.Count,
				deletedStaleCount,
				Math.Round(durationMs, 1));

			return new BackupRestoreOutcome(
				descriptor,
				applyResult,
				auditWrite,
				verifiedSnapshot.Items.Count,
				deletedStaleCount,
				IntegrityVerified: true,
				restoreStartUtc,
				restoreVerifiedUtc,
				durationMs);
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			throw;
		}
		catch (DeckApplyFailedException ex)
		{
			var failedAtUtc = _timeProvider.GetUtcNow().ToUniversalTime();
			var rollbackOutcome = ex.RollbackSucceeded ? "rolled-back" : "rollback-failed";

			await _auditLogger
				.RecordBackupRestoreAsync(
					providerId: provider.ProviderId,
					snapshotId: resolvedSnapshotId,
					hostSchemaVersion: resolvedContractVersion,
					outcome: "failed",
					restoreStartUtc: restoreStartUtc,
					restoreVerifiedUtc: failedAtUtc,
					restoredItemCount: 0,
					integrityVerified: false,
					verifiedZeroExclusions: true,
					rollbackOutcome: rollbackOutcome,
					detail: $"Live restore interrupted ({rollbackOutcome}).",
					cancellationToken: CancellationToken.None)
				.ConfigureAwait(false);

			throw;
		}
		catch (Exception ex)
		{
			var failedAtUtc = _timeProvider.GetUtcNow().ToUniversalTime();
			var verifiedZeroExclusions = ex is not SnapshotLeakDetectedException;
			var errorCode = ex is BackupStoreException bse ? bse.ErrorCode : ex.GetType().Name;

			await _auditLogger
				.RecordBackupRestoreAsync(
					providerId: provider.ProviderId,
					snapshotId: resolvedSnapshotId,
					hostSchemaVersion: resolvedContractVersion,
					outcome: "failed",
					restoreStartUtc: restoreStartUtc,
					restoreVerifiedUtc: failedAtUtc,
					restoredItemCount: 0,
					integrityVerified: false,
					verifiedZeroExclusions: verifiedZeroExclusions,
					rollbackOutcome: "not-needed",
					detail: $"Restore aborted before live apply ({errorCode}).",
					cancellationToken: CancellationToken.None)
				.ConfigureAwait(false);

			throw;
		}
	}
}
