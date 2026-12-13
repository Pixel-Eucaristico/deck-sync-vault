using DeckSyncVault.Plugin.HostStorage;
using DeckSyncVault.Plugin.Snapshots;
using Serilog;

namespace DeckSyncVault.Plugin.Backups;

/// <summary>
/// Result of restoring an encrypted off-machine snapshot onto the local Macro Deck host (E02-REQ-07..09, OKR-3).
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
/// pre-restore snapshot and atomic apply with rollback (INV-1, INV-3, INV-5), and OKR-3 restore timing telemetry.
/// Reusable across GitHub (E02) and Google Drive (E03).
/// </summary>
public sealed class BackupRestoreCoordinator
{
	private readonly IBackupStoreProvider _backupStore;
	private readonly HostStateAdapter _hostStateAdapter;
	private readonly StagedApplyCoordinator _applyCoordinator;
	private readonly GitHubBackupCredentials _credentials;
	private readonly SyncAuditLogger _auditLogger;
	private readonly TimeProvider _timeProvider;
	private readonly ILogger _logger;

	public BackupRestoreCoordinator(
		IBackupStoreProvider backupStore,
		HostStateAdapter hostStateAdapter,
		StagedApplyCoordinator applyCoordinator,
		GitHubBackupCredentials credentials,
		SyncAuditLogger auditLogger,
		TimeProvider timeProvider,
		ILogger logger)
	{
		_backupStore = backupStore ?? throw new ArgumentNullException(nameof(backupStore));
		_hostStateAdapter = hostStateAdapter ?? throw new ArgumentNullException(nameof(hostStateAdapter));
		_applyCoordinator = applyCoordinator ?? throw new ArgumentNullException(nameof(applyCoordinator));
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
	/// Downloads, decrypts, verifies, and atomically restores the selected snapshot from the default store.
	/// </summary>
	public Task<BackupRestoreOutcome> RestoreSnapshotAsync(
		string? snapshotId = null,
		string? recoveryKeyOverride = null,
		CancellationToken cancellationToken = default) =>
		RestoreSnapshotInternalAsync(snapshotId, recoveryKeyOverride, faultHook: null, cancellationToken);

	/// <summary>
	/// Downloads, decrypts, verifies, and atomically restores the selected snapshot from any <see cref="IBackupStoreProvider"/>
	/// (reused by both E02 GitHub and E03 Google Drive).
	/// </summary>
	public Task<BackupRestoreOutcome> RestoreFromProviderAsync(
		IBackupStoreProvider provider,
		string? defaultRecoveryKey,
		string? snapshotId = null,
		string? recoveryKeyOverride = null,
		CancellationToken cancellationToken = default) =>
		RestoreFromProviderInternalAsync(provider, defaultRecoveryKey, snapshotId, recoveryKeyOverride, faultHook: null, cancellationToken);

	internal Task<BackupRestoreOutcome> RestoreSnapshotInternalAsync(
		string? snapshotId,
		string? recoveryKeyOverride,
		Action<ApplyFaultInjectionPoint>? faultHook,
		CancellationToken cancellationToken) =>
		RestoreFromProviderInternalAsync(
			_backupStore,
			_credentials.Current?.OwnerRecoveryKey,
			snapshotId,
			recoveryKeyOverride,
			faultHook,
			cancellationToken);

	internal async Task<BackupRestoreOutcome> RestoreFromProviderInternalAsync(
		IBackupStoreProvider provider,
		string? defaultRecoveryKey,
		string? snapshotId,
		string? recoveryKeyOverride,
		Action<ApplyFaultInjectionPoint>? faultHook,
		CancellationToken cancellationToken)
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
		string? resolvedSchemaVersion = null;

		try
		{
			// Step 1: Validate local host format before downloading or modifying anything (INV-5).
			var initialInspection = await _hostStateAdapter.InspectHostAsync(cancellationToken).ConfigureAwait(false);
			resolvedSchemaVersion = initialInspection.FormatMetadata.LatestMigrationId;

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

			// Step 3: Download, authenticate, decrypt, and verify every item's SHA-256 and INV-4 exclusions BEFORE touching disk.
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

			// Step 4: Apply verified snapshot atomically under the host apply lock with pre-restore snapshot & rollback (INV-1, INV-3).
			var (applyResult, deletedStaleCount) = await _applyCoordinator
				.ExecuteSerializedAsync(
					async ct =>
					{
						var liveInspection = await _hostStateAdapter.InspectHostAsync(ct).ConfigureAwait(false);
						var targetPaths = new HashSet<string>(
							verifiedSnapshot.Items.Select(static i => i.RelativePathUnderData),
							StringComparer.OrdinalIgnoreCase);

						var changes = new List<StagedFileChange>(verifiedSnapshot.Items.Count + liveInspection.SyncableFiles.Count);
						foreach (var item in verifiedSnapshot.Items)
						{
							changes.Add(StagedFileChange.WriteBytes(item.RelativePathUnderData, item.Content));
						}

						var staleCount = 0;
						foreach (var existing in liveInspection.SyncableFiles)
						{
							if (!targetPaths.Contains(existing.RelativePathUnderData))
							{
								changes.Add(StagedFileChange.DeleteFile(existing.RelativePathUnderData));
								staleCount++;
							}
						}

						DeckApplyResult? applied = null;
						if (changes.Count > 0)
						{
							var request = new StagedDeckUpdateRequest(
								Changes: changes,
								Reason: $"restore:{descriptor.SnapshotId}",
								OriginTag: $"backup-restore:{provider.ProviderId}");

							applied = await _applyCoordinator
								.ApplyDeckUpdateUnlockedAsync(
									request,
									reloadProbeAsync: _ => Task.FromResult(ApplyReloadOutcome.RestartConfirmationRequired),
									faultHook: faultHook,
									simulateProcessCrashOnFault: false,
									cancellationToken: ct)
								.ConfigureAwait(false);
						}

						// Step 5: Post-apply on-disk SHA-256 and completeness verification (OKR-3).
						await VerifyRestoredDiskStateAsync(liveInspection.Paths.DataDirectory, verifiedSnapshot, ct)
							.ConfigureAwait(false);

						return (applied, staleCount);
					},
					cancellationToken)
				.ConfigureAwait(false);

			var restoreVerifiedUtc = _timeProvider.GetUtcNow().ToUniversalTime();
			var durationMs = Math.Max(0, (restoreVerifiedUtc - restoreStartUtc).TotalMilliseconds);

			var auditWrite = await _auditLogger
				.RecordBackupRestoreAsync(
					providerId: provider.ProviderId,
					snapshotId: descriptor.SnapshotId,
					hostSchemaVersion: resolvedSchemaVersion,
					outcome: "succeeded",
					restoreStartUtc: restoreStartUtc,
					restoreVerifiedUtc: restoreVerifiedUtc,
					restoredItemCount: verifiedSnapshot.Items.Count,
					integrityVerified: true,
					verifiedZeroExclusions: applyResult?.VerifiedZeroExclusions ?? true,
					rollbackOutcome: "not-needed",
					detail: $"Restored {verifiedSnapshot.Items.Count} verified items ({deletedStaleCount} stale items removed) from {descriptor.OriginHostId}.",
					cancellationToken: cancellationToken)
				.ConfigureAwait(false);

			_logger.Information(
				"Restored verified snapshot {SnapshotId} from {ProviderId} ({ItemCount} items, {StaleCount} stale removed, {DurationMs} ms).",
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
					hostSchemaVersion: resolvedSchemaVersion,
					outcome: "failed",
					restoreStartUtc: restoreStartUtc,
					restoreVerifiedUtc: failedAtUtc,
					restoredItemCount: 0,
					integrityVerified: false,
					verifiedZeroExclusions: true,
					rollbackOutcome: rollbackOutcome,
					detail: $"Restore apply interrupted ({rollbackOutcome}).",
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
					hostSchemaVersion: resolvedSchemaVersion,
					outcome: "failed",
					restoreStartUtc: restoreStartUtc,
					restoreVerifiedUtc: failedAtUtc,
					restoredItemCount: 0,
					integrityVerified: false,
					verifiedZeroExclusions: verifiedZeroExclusions,
					rollbackOutcome: "not-needed",
					detail: $"Restore aborted before host commit ({errorCode}).",
					cancellationToken: CancellationToken.None)
				.ConfigureAwait(false);

			throw;
		}
	}

	private static async Task VerifyRestoredDiskStateAsync(
		string dataDirectory,
		CanonicalSnapshot expectedSnapshot,
		CancellationToken cancellationToken)
	{
		var currentFiles = HostExclusionPolicy.EnumerateSyncableFiles(dataDirectory);
		if (currentFiles.Count != expectedSnapshot.Items.Count)
		{
			throw new SnapshotFormatException(
				$"Post-restore verification count mismatch: expected {expectedSnapshot.Items.Count} syncable files, found {currentFiles.Count}.");
		}

		var diskLookup = currentFiles.ToDictionary(
			static f => f.RelativePathUnderData,
			StringComparer.OrdinalIgnoreCase);

		foreach (var item in expectedSnapshot.Items)
		{
			cancellationToken.ThrowIfCancellationRequested();

			if (!diskLookup.TryGetValue(item.RelativePathUnderData, out var diskEntry))
			{
				throw new SnapshotFormatException(
					$"Post-restore verification failed: expected file '{item.RelativePathUnderData}' is missing on disk.");
			}

			var actualSha256 = await AtomicFileOperations
				.ComputeFileSha256Async(diskEntry.FullPath, cancellationToken)
				.ConfigureAwait(false);

			if (!string.Equals(actualSha256, item.Sha256, StringComparison.OrdinalIgnoreCase))
			{
				throw new SnapshotFormatException(
					$"Post-restore SHA-256 verification failed for '{item.RelativePathUnderData}': expected '{item.Sha256}', got '{actualSha256}'.");
			}
		}
	}
}
