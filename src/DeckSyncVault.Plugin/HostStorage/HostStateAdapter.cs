using Serilog;

namespace DeckSyncVault.Plugin.HostStorage;

/// <summary>
/// Result of inspecting a Macro Deck 3 host installation after schema validation and INV-4 filtering.
/// </summary>
public sealed record HostInspectionResult(
	HostPaths Paths,
	HostFormatMetadata FormatMetadata,
	IReadOnlyList<SyncableFileEntry> SyncableFiles,
	int SyncableFileCount,
	long TotalSyncableBytes);

/// <summary>
/// Coordinates host path resolution, schema version verification (INV-5), secret exclusions (INV-4),
/// pre-change snapshots (INV-1), staged atomic applies with rollback (INV-3), and OKR-1/OKR-2 telemetry.
/// </summary>
public sealed class HostStateAdapter
{
	private readonly HostPathResolver _pathResolver;
	private readonly HostSchemaGuard _schemaGuard;
	private readonly PreChangeSnapshotStore _snapshotStore;
	private readonly StagedApplyCoordinator _applyCoordinator;
	private readonly SyncAuditLogger _auditLogger;
	private readonly ILogger _logger;

	public HostStateAdapter(
		HostPathResolver pathResolver,
		HostSchemaGuard schemaGuard,
		PreChangeSnapshotStore snapshotStore,
		StagedApplyCoordinator applyCoordinator,
		SyncAuditLogger auditLogger,
		ILogger logger)
	{
		_pathResolver = pathResolver;
		_schemaGuard = schemaGuard;
		_snapshotStore = snapshotStore;
		_applyCoordinator = applyCoordinator;
		_auditLogger = auditLogger;
		_logger = logger.ForContext<HostStateAdapter>();
	}

	/// <summary>
	/// Inspects the Macro Deck host folder, validates the schema version, and enumerates syncable files.
	/// </summary>
	public async Task<HostInspectionResult> InspectHostAsync(CancellationToken cancellationToken = default)
	{
		var paths = _pathResolver.ResolveAndValidateHostPaths();
		var metadata = await _schemaGuard.ValidateAsync(paths, cancellationToken).ConfigureAwait(false);
		var syncableFiles = HostExclusionPolicy.EnumerateSyncableFiles(paths.DataDirectory);

		long totalBytes = 0;
		foreach (var file in syncableFiles)
		{
			totalBytes += file.SizeBytes;
		}

		_logger.Information(
			"Validated Macro Deck host schema {MigrationId} with {ProfileCount} profiles and {FileCount} syncable files ({TotalBytes} bytes).",
			metadata.LatestMigrationId,
			metadata.ProfileCount,
			syncableFiles.Count,
			totalBytes);

		return new HostInspectionResult(paths, metadata, syncableFiles, syncableFiles.Count, totalBytes);
	}

	/// <summary>
	/// Validates the Macro Deck host folder, creates a dated pre-change snapshot under plugin storage,
	/// and records OKR-2 snapshot audit telemetry.
	/// </summary>
	public async Task<PreChangeSnapshotResult> CreatePreChangeSnapshotAsync(
		string? reason = null,
		CancellationToken cancellationToken = default)
	{
		var (result, _) = await CreatePreChangeSnapshotWithAuditAsync(reason, cancellationToken).ConfigureAwait(false);
		return result;
	}

	internal Task<(PreChangeSnapshotResult Result, AuditWriteResult AuditWrite)> CreatePreChangeSnapshotWithAuditAsync(
		string? reason,
		CancellationToken cancellationToken) =>
		_applyCoordinator.ExecuteSerializedAsync(
			async ct =>
			{
				var inspection = await InspectHostAsync(ct).ConfigureAwait(false);

				try
				{
					var result = await _snapshotStore.CreateSnapshotAsync(inspection, reason, ct)
						.ConfigureAwait(false);

					var auditWrite = await _auditLogger
						.RecordSnapshotAsync(
							result.SnapshotId,
							outcome: "succeeded",
							verifiedZeroExclusions: result.VerifiedZeroExclusions,
							detail: $"Created snapshot with {result.FileCount} files ({result.TotalBytes} bytes).",
							ct)
						.ConfigureAwait(false);

					_logger.Information(
						"Created pre-change snapshot {SnapshotId} ({FileCount} files, {TotalBytes} bytes, zero exclusions verified).",
						result.SnapshotId,
						result.FileCount,
						result.TotalBytes);

					return (result, auditWrite);
				}
				catch (SnapshotLeakDetectedException)
				{
					await _auditLogger
						.RecordSnapshotAsync(
							snapshotId: null,
							outcome: "failed",
							verifiedZeroExclusions: false,
							detail: "Pre-change snapshot rejected by INV-4 exclusion or secret verification.",
							CancellationToken.None)
						.ConfigureAwait(false);
					throw;
				}
			},
			cancellationToken);

	internal Task<(TPrepared Prepared, DeckApplyResult ApplyResult)> ApplyPreparedUpdateSerializedAsync<TPrepared>(
		Func<HostInspectionResult, CancellationToken, Task<(TPrepared Prepared, StagedDeckUpdateRequest Request)>> prepareAsync,
		Func<TPrepared, CancellationToken, Task<ApplyReloadOutcome>>? reloadProbeAsync,
		CancellationToken cancellationToken) =>
		_applyCoordinator.ExecuteSerializedAsync(
			async ct =>
			{
				var inspection = await InspectHostAsync(ct).ConfigureAwait(false);
				var (prepared, request) = await prepareAsync(inspection, ct).ConfigureAwait(false);
				var applyResult = await _applyCoordinator
					.ApplyDeckUpdateUnlockedAsync(
						request,
						reloadProbeAsync is null ? null : probeCt => reloadProbeAsync(prepared, probeCt),
						faultHook: null,
						simulateProcessCrashOnFault: false,
						ct)
					.ConfigureAwait(false);

				return (prepared, applyResult);
			},
			cancellationToken);

	/// <summary>
	/// Validates the host schema (INV-5), captures a pre-change snapshot (INV-1), applies syncable updates
	/// atomically through staging with automatic rollback on interruption (INV-3), and records OKR-1/OKR-2 telemetry.
	/// </summary>
	public Task<DeckApplyResult> ApplyDeckUpdateAsync(
		StagedDeckUpdateRequest request,
		Func<CancellationToken, Task<ApplyReloadOutcome>>? reloadProbeAsync = null,
		CancellationToken cancellationToken = default) =>
		_applyCoordinator.ApplyDeckUpdateAsync(request, reloadProbeAsync, cancellationToken);

	/// <summary>
	/// Explicitly restores Macro Deck's syncable <c>data/</c> directory from a verified pre-change snapshot
	/// while leaving excluded host files untouched (INV-3, INV-4).
	/// </summary>
	public Task<SnapshotRestoreResult> RollbackFromSnapshotAsync(
		string snapshotDirectory,
		CancellationToken cancellationToken = default) =>
		_applyCoordinator.RollbackFromSnapshotAsync(snapshotDirectory, cancellationToken);

	/// <summary>
	/// Recovers any incomplete apply journals left behind by a mid-apply crash or interruption (INV-3).
	/// </summary>
	public Task<InterruptedApplyRecoveryResult> RecoverInterruptedAppliesAsync(
		CancellationToken cancellationToken = default) =>
		_applyCoordinator.RecoverInterruptedAppliesAsync(cancellationToken);

	internal Task<(InterruptedApplyRecoveryResult Result, bool AnyAuditAttempted, bool AllAuditWritesPersisted)>
		RecoverInterruptedAppliesWithAuditAsync(CancellationToken cancellationToken = default) =>
		_applyCoordinator.RecoverInterruptedAppliesWithAuditAsync(cancellationToken);
}
