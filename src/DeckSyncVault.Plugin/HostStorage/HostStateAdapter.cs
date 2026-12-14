using DeckSyncVault.Plugin.Snapshots;
using Serilog;

namespace DeckSyncVault.Plugin.HostStorage;

/// <summary>
/// Result of inspecting the running Macro Deck 3 host exclusively through the official
/// <c>macrodeck-mcp/1</c> local loopback API.
/// </summary>
public sealed record HostInspectionResult(
	string ContractVersion,
	int ProfileCount,
	IReadOnlyList<CanonicalSnapshotItem> SyncableItems,
	int SyncableItemCount,
	long TotalSyncableBytes);

/// <summary>
/// Serializes live Macro Deck API reads, pre-change snapshots, restores, and 1-click rollbacks/undos
/// strictly through <see cref="LiveMcpDeckApplier"/> and plugin-private storage (INV-1, INV-3, INV-4, INV-5).
/// Never reads or writes Macro Deck's <c>data/</c> directory or <c>database.db</c>.
/// </summary>
public sealed class HostStateAdapter : IDisposable
{
	private readonly LiveMcpDeckApplier _liveMcpApplier;
	private readonly PreChangeSnapshotStore _snapshotStore;
	private readonly SyncAuditLogger _auditLogger;
	private readonly TimeProvider _timeProvider;
	private readonly ILogger _logger;
	private readonly SemaphoreSlim _operationGate = new(1, 1);

	public HostStateAdapter(
		LiveMcpDeckApplier liveMcpApplier,
		PreChangeSnapshotStore snapshotStore,
		SyncAuditLogger auditLogger,
		TimeProvider timeProvider,
		ILogger logger)
	{
		_liveMcpApplier = liveMcpApplier ?? throw new ArgumentNullException(nameof(liveMcpApplier));
		_snapshotStore = snapshotStore ?? throw new ArgumentNullException(nameof(snapshotStore));
		_auditLogger = auditLogger ?? throw new ArgumentNullException(nameof(auditLogger));
		_timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
		_logger = (logger ?? throw new ArgumentNullException(nameof(logger))).ForContext<HostStateAdapter>();
	}

	/// <summary>
	/// Serializes concurrent state capture, sync apply, backup restore, and rollback operations.
	/// </summary>
	public async Task<T> ExecuteSerializedAsync<T>(
		Func<CancellationToken, Task<T>> operation,
		CancellationToken cancellationToken = default)
	{
		ArgumentNullException.ThrowIfNull(operation);
		await _operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			return await operation(cancellationToken).ConfigureAwait(false);
		}
		finally
		{
			_operationGate.Release();
		}
	}

	/// <summary>
	/// Verifies <c>macrodeck-mcp/1</c> connectivity and contract version and captures all live syncable entities.
	/// </summary>
	public async Task<HostInspectionResult> InspectHostAsync(CancellationToken cancellationToken = default)
	{
		var captured = await _liveMcpApplier.CaptureLiveEntitiesAsync(cancellationToken).ConfigureAwait(false);

		long totalBytes = 0;
		foreach (var item in captured.Items)
		{
			totalBytes += item.SizeBytes;
		}

		_logger.Information(
			"Validated Macro Deck local API ({ContractVersion}) with {ProfileCount} profile(s) and {ItemCount} syncable entities ({TotalBytes} bytes).",
			captured.ContractVersion,
			captured.ProfileCount,
			captured.Items.Count,
			totalBytes);

		return new HostInspectionResult(
			captured.ContractVersion,
			captured.ProfileCount,
			captured.Items,
			captured.Items.Count,
			totalBytes);
	}

	/// <summary>
	/// Captures the live Macro Deck state exclusively via <c>macrodeck-mcp/1</c>.
	/// </summary>
	public Task<HostInspectionResult> CaptureLiveSnapshotAsync(CancellationToken cancellationToken = default) =>
		InspectHostAsync(cancellationToken);

	/// <summary>
	/// Captures a dated pre-change snapshot of live API state inside plugin-private storage and logs OKR-2 audit telemetry.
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
		ExecuteSerializedAsync(
			ct => CreatePreChangeSnapshotUnlockedAsync(reason, ct),
			cancellationToken);

	internal async Task<(PreChangeSnapshotResult Result, AuditWriteResult AuditWrite)> CreatePreChangeSnapshotUnlockedAsync(
		string? reason,
		CancellationToken ct)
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
					detail: $"Created API snapshot with {result.FileCount} entities ({result.TotalBytes} bytes).",
					ct)
				.ConfigureAwait(false);

			_logger.Information(
				"Created pre-change snapshot {SnapshotId} ({FileCount} entities, {TotalBytes} bytes, zero exclusions verified).",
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
	}

	/// <summary>
	/// Captures a pre-change snapshot and restores the live Macro Deck state to <paramref name="targetItems"/>
	/// via <c>macrodeck-mcp/1</c> (zero disk writes, zero restart). Must be called inside <see cref="ExecuteSerializedAsync{T}"/>.
	/// </summary>
	internal async Task<(DeckApplyResult ApplyResult, int DeletedStaleCount)> ApplyRestoreItemsUnlockedAsync(
		IReadOnlyList<CanonicalSnapshotItem> targetItems,
		string reason,
		CancellationToken ct)
	{
		var startedUtc = _timeProvider.GetUtcNow().ToUniversalTime();
		var applyId = $"api-{Guid.NewGuid().ToString("N")[..12]}";
		var (preSnapshot, _) = await CreatePreChangeSnapshotUnlockedAsync(reason, ct).ConfigureAwait(false);

		try
		{
			var restoreSummary = await _liveMcpApplier.ApplyRestoreSnapshotAsync(targetItems, ct).ConfigureAwait(false);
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
					detail: $"Applied {restoreSummary.ChangesApplied} live API change(s) ({restoreSummary.DeletedStaleCount} stale removed).",
					cancellationToken: ct)
				.ConfigureAwait(false);

			var result = new DeckApplyResult(
				ApplyId: applyId,
				SnapshotId: preSnapshot.SnapshotId,
				SnapshotDirectory: preSnapshot.SnapshotDirectory,
				AppliedRelativePaths: targetItems.Select(static i => i.RelativePathUnderData).ToArray(),
				BatchIds: restoreSummary.BatchIds,
				ApplyStartedUtc: startedUtc,
				ApplyVerifiedUtc: verifiedUtc,
				DurationMs: durationMs,
				ReloadOutcome: ApplyReloadOutcome.LiveReloaded,
				VerifiedZeroExclusions: true,
				AuditPersisted: auditWrite.Persisted,
				AuditErrorMessage: auditWrite.ErrorMessage);

			return (result, restoreSummary.DeletedStaleCount);
		}
		catch (OperationCanceledException) when (ct.IsCancellationRequested)
		{
			throw;
		}
		catch (Exception ex)
		{
			var rollbackSucceeded = false;
			Exception? rollbackException = null;
			try
			{
				var (_, preItems) = await _snapshotStore
					.LoadSnapshotItemsAsync(preSnapshot.SnapshotDirectory, CancellationToken.None)
					.ConfigureAwait(false);
				await _liveMcpApplier.ApplyRestoreSnapshotAsync(preItems, CancellationToken.None).ConfigureAwait(false);
				rollbackSucceeded = true;
			}
			catch (Exception rbEx)
			{
				rollbackException = rbEx;
			}

			await _auditLogger
				.RecordRollbackAsync(
					operation: "rollback",
					applyId: applyId,
					snapshotId: preSnapshot.SnapshotId,
					outcome: rollbackSucceeded ? "rolled-back" : "rollback-failed",
					verifiedZeroExclusions: true,
					detail: rollbackSucceeded ? "Automatic live rollback succeeded after API apply failure." : "Automatic live rollback failed.",
					cancellationToken: CancellationToken.None)
				.ConfigureAwait(false);

			throw new DeckApplyFailedException(
				$"Live Macro Deck API apply '{applyId}' failed.",
				applyId,
				preSnapshot.SnapshotId,
				rollbackSucceeded,
				ex,
				rollbackException);
		}
	}

	/// <summary>
	/// Reverts recent changes using the official <c>macrodeck-mcp/1</c> <c>undo</c> tool when no specific
	/// snapshot directory is requested and a recent batch exists, or restores the specified/newest
	/// verified pre-change snapshot live through <c>macrodeck-mcp/1</c> (zero disk writes, zero restart).
	/// </summary>
	public Task<SnapshotRestoreResult> RollbackLatestOrSnapshotAsync(
		string? snapshotDirectory = null,
		CancellationToken cancellationToken = default) =>
		ExecuteSerializedAsync(
			async ct =>
			{
				if (string.IsNullOrWhiteSpace(snapshotDirectory) && _liveMcpApplier.LatestBatchId is not null)
				{
					var undo = await _liveMcpApplier.UndoLatestBatchAsync(batchId: null, ct).ConfigureAwait(false);
					if (undo.Undone)
					{
						var undoneBatch = undo.BatchId ?? "latest";
						await _auditLogger
							.RecordRollbackAsync(
								operation: "rollback",
								applyId: undoneBatch,
								snapshotId: undoneBatch,
								outcome: "rolled-back",
								verifiedZeroExclusions: true,
								detail: $"Reverted batch '{undoneBatch}' live via official macrodeck-mcp/1 undo.",
								cancellationToken: ct)
							.ConfigureAwait(false);

						return new SnapshotRestoreResult(
							SnapshotId: undoneBatch,
							RestoredItemCount: 1,
							DeletedOrphanedItemCount: 0,
							AppliedBatchIds: [undoneBatch],
							UsedOfficialUndo: true,
							VerifiedZeroExclusions: true);
					}
				}

				var targetDir = snapshotDirectory;
				if (string.IsNullOrWhiteSpace(targetDir))
				{
					var dirs = _snapshotStore.ListSnapshotDirectories();
					if (dirs.Count == 0)
					{
						throw new FileNotFoundException("No local pre-change snapshots are available to roll back to.");
					}

					targetDir = dirs[0];
				}

				var (manifest, items) = await _snapshotStore.LoadSnapshotItemsAsync(targetDir, ct).ConfigureAwait(false);
				var restore = await _liveMcpApplier.ApplyRestoreSnapshotAsync(items, ct).ConfigureAwait(false);

				await _auditLogger
					.RecordRollbackAsync(
						operation: "rollback",
						applyId: restore.BatchIds.Count > 0 ? restore.BatchIds[0] : null,
						snapshotId: manifest.SnapshotId,
						outcome: "rolled-back",
						verifiedZeroExclusions: true,
						detail: $"Restored {restore.RestoredItemCount} entities ({restore.DeletedStaleCount} stale removed) live from snapshot '{manifest.SnapshotId}'.",
						cancellationToken: ct)
					.ConfigureAwait(false);

				return new SnapshotRestoreResult(
					SnapshotId: manifest.SnapshotId,
					RestoredItemCount: restore.RestoredItemCount,
					DeletedOrphanedItemCount: restore.DeletedStaleCount,
					AppliedBatchIds: restore.BatchIds,
					UsedOfficialUndo: false,
					VerifiedZeroExclusions: true);
			},
			cancellationToken);

	public void Dispose() => _operationGate.Dispose();
}
