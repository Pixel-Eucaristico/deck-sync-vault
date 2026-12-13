using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using Serilog;

namespace DeckSyncVault.Plugin.HostStorage;

internal sealed record ApplyJournalEntry(
	string RelativePathUnderData,
	bool Delete,
	bool ExistedBeforeApply);

internal sealed record ApplyJournal(
	int FormatVersion,
	string ApplyId,
	string SnapshotId,
	string SnapshotDirectory,
	string HostRootDirectory,
	string TargetDataDirectory,
	string Status,
	DateTimeOffset StartedAtUtc,
	DateTimeOffset UpdatedAtUtc,
	string? Reason,
	string? OriginTag,
	IReadOnlyList<ApplyJournalEntry> Entries);

/// <summary>
/// Executes transactional staged deck applies with pre-apply INV-5 schema verification, INV-1 pre-change
/// snapshots, same-volume atomic swaps, INV-3 automatic rollback, and startup crash recovery.
/// </summary>
public sealed class StagedApplyCoordinator : IDisposable
{
	internal const int CurrentJournalFormatVersion = 1;
	internal const string JournalFileName = "apply-journal.json";
	internal const string StatusStaging = "staging";
	internal const string StatusCommitting = "committing";
	internal const string StatusCommitted = "committed";
	internal const string StatusRolledBack = "rolled-back";
	internal const string StatusRollbackFailed = "rollback-failed";

	private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

	private static readonly JsonSerializerOptions JsonOptions = new()
	{
		WriteIndented = true,
		PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
	};

	private readonly HostPathResolver _pathResolver;
	private readonly HostSchemaGuard _schemaGuard;
	private readonly PreChangeSnapshotStore _snapshotStore;
	private readonly SyncAuditLogger _auditLogger;
	private readonly TimeProvider _timeProvider;
	private readonly ILogger _logger;
	private readonly SemaphoreSlim _applyGate = new(1, 1);

	public StagedApplyCoordinator(
		HostPathResolver pathResolver,
		HostSchemaGuard schemaGuard,
		PreChangeSnapshotStore snapshotStore,
		SyncAuditLogger auditLogger,
		TimeProvider timeProvider,
		ILogger logger)
	{
		_pathResolver = pathResolver;
		_schemaGuard = schemaGuard;
		_snapshotStore = snapshotStore;
		_auditLogger = auditLogger;
		_timeProvider = timeProvider;
		_logger = logger.ForContext<StagedApplyCoordinator>();
	}

	/// <summary>
	/// Applies a batch of syncable file updates atomically with pre-apply schema verification (INV-5),
	/// pre-change snapshot capture (INV-1), atomic swap, automatic rollback on interruption (INV-3),
	/// and OKR-1/OKR-2 audit telemetry.
	/// </summary>
	public Task<DeckApplyResult> ApplyDeckUpdateAsync(
		StagedDeckUpdateRequest request,
		Func<CancellationToken, Task<ApplyReloadOutcome>>? reloadProbeAsync = null,
		CancellationToken cancellationToken = default) =>
		ApplyDeckUpdateInternalAsync(
			request,
			reloadProbeAsync,
			faultHook: null,
			simulateProcessCrashOnFault: false,
			cancellationToken);

	internal async Task<T> ExecuteSerializedAsync<T>(
		Func<CancellationToken, Task<T>> action,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(action);
		cancellationToken.ThrowIfCancellationRequested();

		await _applyGate.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			return await action(cancellationToken).ConfigureAwait(false);
		}
		finally
		{
			_applyGate.Release();
		}
	}

	internal async Task<DeckApplyResult> ApplyDeckUpdateInternalAsync(
		StagedDeckUpdateRequest request,
		Func<CancellationToken, Task<ApplyReloadOutcome>>? reloadProbeAsync,
		Action<ApplyFaultInjectionPoint>? faultHook,
		bool simulateProcessCrashOnFault,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(request);
		cancellationToken.ThrowIfCancellationRequested();

		await _applyGate.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			return await ApplyDeckUpdateUnlockedAsync(
				request,
				reloadProbeAsync,
				faultHook,
				simulateProcessCrashOnFault,
				cancellationToken).ConfigureAwait(false);
		}
		finally
		{
			_applyGate.Release();
		}
	}

	internal async Task<DeckApplyResult> ApplyDeckUpdateUnlockedAsync(
		StagedDeckUpdateRequest request,
		Func<CancellationToken, Task<ApplyReloadOutcome>>? reloadProbeAsync,
		Action<ApplyFaultInjectionPoint>? faultHook,
		bool simulateProcessCrashOnFault,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(request);
		cancellationToken.ThrowIfCancellationRequested();

		var validatedChanges = ValidateAndNormalizeRequest(request);
		var applyStartedUtc = _timeProvider.GetUtcNow().ToUniversalTime();

		// Block new applies if an unresolved committing or rollback-failed journal exists from a prior interruption.
		await EnsureNoUnresolvedApplyJournalsAsync(cancellationToken).ConfigureAwait(false);

		// Step 1: Resolve host paths and enforce INV-5 BEFORE snapshotting or mutating anything.
		var paths = _pathResolver.ResolveAndValidateHostPaths();
		var metadata = await _schemaGuard.ValidateAsync(paths, cancellationToken).ConfigureAwait(false);

		// Step 2: Validate every staged profile JSON against INV-5 BEFORE snapshotting or mutating host files.
		await ValidateStagedProfilesAsync(validatedChanges, cancellationToken).ConfigureAwait(false);

		// Verify all target paths resolve safely inside data/ without symlinks before creating snapshot.
		var destinationPaths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		foreach (var change in validatedChanges)
		{
			destinationPaths[change.NormalizedPath] = AtomicFileOperations.ResolveSyncableDestinationPath(
				paths.DataDirectory,
				change.NormalizedPath);
		}

		// Step 3: Capture dated pre-change snapshot (INV-1) and record OKR-2 snapshot audit.
		var syncableFiles = HostExclusionPolicy.EnumerateSyncableFiles(paths.DataDirectory);
		long totalBytes = 0;
		foreach (var file in syncableFiles)
		{
			totalBytes += file.SizeBytes;
		}

		var inspection = new HostInspectionResult(paths, metadata, syncableFiles, syncableFiles.Count, totalBytes);
		PreChangeSnapshotResult snapshot;
		AuditWriteResult snapshotAudit;
		try
		{
			snapshot = await _snapshotStore
				.CreateSnapshotAsync(inspection, request.Reason ?? "pre-apply", cancellationToken)
				.ConfigureAwait(false);

			snapshotAudit = await _auditLogger
				.RecordSnapshotAsync(
					snapshot.SnapshotId,
					outcome: "succeeded",
					verifiedZeroExclusions: snapshot.VerifiedZeroExclusions,
					detail: $"Pre-apply snapshot captured ({snapshot.FileCount} files).",
					cancellationToken)
				.ConfigureAwait(false);
		}
		catch (SnapshotLeakDetectedException)
		{
			await _auditLogger
				.RecordSnapshotAsync(
					snapshotId: null,
					outcome: "failed",
					verifiedZeroExclusions: false,
					detail: "Pre-apply snapshot rejected by INV-4 exclusion or secret verification.",
					CancellationToken.None)
				.ConfigureAwait(false);
			throw;
		}

		var applyId = Guid.NewGuid().ToString("N")[..12];
		var stagingRoot = _pathResolver.ResolveApplyStagingRootDirectory();
		Directory.CreateDirectory(stagingRoot);

		var stagingDirectory = Path.Combine(stagingRoot, applyId);
		var stagedFilesRoot = Path.Combine(stagingDirectory, "files");
		var journalPath = Path.Combine(stagingDirectory, JournalFileName);

		var journalEntries = validatedChanges
			.Select(change => new ApplyJournalEntry(
				change.NormalizedPath,
				change.Change.Delete,
				ExistedBeforeApply: File.Exists(destinationPaths[change.NormalizedPath])))
			.ToArray();

		var orphanCandidates = journalEntries
			.Where(static entry => !entry.Delete && !entry.ExistedBeforeApply)
			.Select(static entry => entry.RelativePathUnderData)
			.ToArray();

		var journal = new ApplyJournal(
			CurrentJournalFormatVersion,
			applyId,
			snapshot.SnapshotId,
			snapshot.SnapshotDirectory,
			paths.HostRootDirectory,
			paths.DataDirectory,
			StatusStaging,
			applyStartedUtc,
			applyStartedUtc,
			SanitizeOptionalText(request.Reason),
			SanitizeOptionalText(request.OriginTag),
			journalEntries);

		try
		{
			Directory.CreateDirectory(stagedFilesRoot);
			await WriteJournalAsync(journalPath, journal, cancellationToken).ConfigureAwait(false);
			faultHook?.Invoke(ApplyFaultInjectionPoint.AfterJournalCreated);

			// Step 4: Write all staged file payloads inside plugin staging storage.
			foreach (var item in validatedChanges)
			{
				cancellationToken.ThrowIfCancellationRequested();
				if (item.Change.Delete)
				{
					continue;
				}

				var stagedFilePath = Path.Combine(
					stagedFilesRoot,
					item.NormalizedPath.Replace('/', Path.DirectorySeparatorChar));
				await AtomicFileOperations
					.WriteBytesAtomicallyAsync(stagedFilePath, item.Change.Content!.Value, $"stage-{applyId}", cancellationToken)
					.ConfigureAwait(false);
			}

			faultHook?.Invoke(ApplyFaultInjectionPoint.AfterStagingFilesWritten);

			// Step 5: Transition journal to committing and atomically swap staged files into data/.
			journal = journal with
			{
				Status = StatusCommitting,
				UpdatedAtUtc = _timeProvider.GetUtcNow().ToUniversalTime(),
			};
			await WriteJournalAsync(journalPath, journal, cancellationToken).ConfigureAwait(false);
			faultHook?.Invoke(ApplyFaultInjectionPoint.BeforeCommitSwap);

			for (var i = 0; i < validatedChanges.Count; i++)
			{
				cancellationToken.ThrowIfCancellationRequested();

				var item = validatedChanges[i];
				var destinationPath = destinationPaths[item.NormalizedPath];

				if (item.Change.Delete)
				{
					await AtomicFileOperations
						.DeleteFileWithRetryAsync(destinationPath, cancellationToken)
						.ConfigureAwait(false);
				}
				else
				{
					var stagedFilePath = Path.Combine(
						stagedFilesRoot,
						item.NormalizedPath.Replace('/', Path.DirectorySeparatorChar));
					var stagedBytes = await File.ReadAllBytesAsync(stagedFilePath, cancellationToken)
						.ConfigureAwait(false);
					await AtomicFileOperations
						.WriteBytesAtomicallyAsync(destinationPath, stagedBytes, $"commit-{applyId}", cancellationToken)
						.ConfigureAwait(false);
				}

				if (i == 0)
				{
					faultHook?.Invoke(ApplyFaultInjectionPoint.MidCommitAfterFirstFile);
				}
			}

			faultHook?.Invoke(ApplyFaultInjectionPoint.AfterCommitBeforeJournalComplete);

			// Step 6: Post-commit schema verification (INV-5) before finalizing journal.
			await _schemaGuard.ValidateAsync(paths, cancellationToken).ConfigureAwait(false);

			journal = journal with
			{
				Status = StatusCommitted,
				UpdatedAtUtc = _timeProvider.GetUtcNow().ToUniversalTime(),
			};
			await WriteJournalAsync(journalPath, journal, cancellationToken).ConfigureAwait(false);
			AtomicFileOperations.TryDeleteDirectory(stagingDirectory);
		}
		catch (Exception applyEx)
		{
			if (simulateProcessCrashOnFault)
			{
				throw;
			}

			AtomicFileOperations.CleanupTempFiles(paths.DataDirectory, $".dsv-commit-{applyId}-*.tmp");

			_logger.Warning(
				"Atomic deck apply {ApplyId} failed ({ExceptionType}); rolling back from snapshot {SnapshotId}.",
				applyId,
				applyEx.GetType().Name,
				snapshot.SnapshotId);

			try
			{
				var restoreResult = await _snapshotStore
					.RestoreSnapshotAsync(
						snapshot.SnapshotDirectory,
						paths.DataDirectory,
						orphanCandidates,
						CancellationToken.None)
					.ConfigureAwait(false);

				journal = journal with
				{
					Status = StatusRolledBack,
					UpdatedAtUtc = _timeProvider.GetUtcNow().ToUniversalTime(),
				};
				await TryWriteJournalAsync(journalPath, journal).ConfigureAwait(false);
				AtomicFileOperations.TryDeleteDirectory(stagingDirectory);

				var rolledBackAtUtc = _timeProvider.GetUtcNow().ToUniversalTime();
				var rollbackDurationMs = Math.Max(0, (rolledBackAtUtc - applyStartedUtc).TotalMilliseconds);

				await _auditLogger
					.RecordRollbackAsync(
						operation: "rollback",
						applyId,
						snapshot.SnapshotId,
						outcome: "rolled-back",
						verifiedZeroExclusions: restoreResult.VerifiedZeroExclusions,
						detail: $"Restored {restoreResult.RestoredFileCount} files and removed {restoreResult.DeletedOrphanedFileCount} orphaned file(s).",
						CancellationToken.None)
					.ConfigureAwait(false);

				await _auditLogger
					.RecordApplyAsync(
						applyId,
						snapshot.SnapshotId,
						outcome: "rolled-back",
						applyStartedUtc,
						rolledBackAtUtc,
						rollbackDurationMs,
						ApplyReloadOutcome.RolledBack,
						verifiedZeroExclusions: restoreResult.VerifiedZeroExclusions,
						detail: $"Apply interrupted ({applyEx.GetType().Name}); host state restored from snapshot.",
						CancellationToken.None)
					.ConfigureAwait(false);

				if (applyEx is OperationCanceledException && cancellationToken.IsCancellationRequested)
				{
					ExceptionDispatchInfo.Capture(applyEx).Throw();
				}

				throw new DeckApplyFailedException(
					$"Deck apply '{applyId}' was interrupted and rolled back to pre-change snapshot '{snapshot.SnapshotId}'.",
					applyId,
					snapshot.SnapshotId,
					rollbackSucceeded: true,
					applyEx);
			}
			catch (DeckApplyFailedException)
			{
				throw;
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception rollbackEx)
			{
				journal = journal with
				{
					Status = StatusRollbackFailed,
					UpdatedAtUtc = _timeProvider.GetUtcNow().ToUniversalTime(),
				};
				await TryWriteJournalAsync(journalPath, journal).ConfigureAwait(false);

				_logger.Error(
					"Rollback from snapshot {SnapshotId} failed after interrupted apply {ApplyId}: {RollbackErrorType}.",
					snapshot.SnapshotId,
					applyId,
					rollbackEx.GetType().Name);

				await _auditLogger
					.RecordRollbackAsync(
						operation: "rollback",
						applyId,
						snapshot.SnapshotId,
						outcome: "failed",
						verifiedZeroExclusions: false,
						detail: $"Rollback failed ({rollbackEx.GetType().Name}).",
						CancellationToken.None)
					.ConfigureAwait(false);

				throw new DeckApplyFailedException(
					$"Deck apply '{applyId}' failed and automatic rollback from snapshot '{snapshot.SnapshotId}' also failed.",
					applyId,
					snapshot.SnapshotId,
					rollbackSucceeded: false,
					applyEx,
					rollbackEx);
			}
		}

		// Step 7: Commit is durable and verified; never roll back after StatusCommitted.
		ApplyReloadOutcome reloadOutcome;
		if (reloadProbeAsync is not null)
		{
			try
			{
				reloadOutcome = await reloadProbeAsync(cancellationToken).ConfigureAwait(false);
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception probeEx)
			{
				_logger.Warning(
					"Post-commit host reload probe failed for apply {ApplyId} ({ErrorType}); falling back to restart confirmation (AD-3).",
					applyId,
					probeEx.GetType().Name);
				reloadOutcome = ApplyReloadOutcome.RestartConfirmationRequired;
			}
		}
		else
		{
			reloadOutcome = ApplyReloadOutcome.RestartConfirmationRequired;
		}

		var applyVerifiedUtc = _timeProvider.GetUtcNow().ToUniversalTime();
		var durationMs = Math.Max(0, (applyVerifiedUtc - applyStartedUtc).TotalMilliseconds);

		var applyAudit = await _auditLogger
			.RecordApplyAsync(
				applyId,
				snapshot.SnapshotId,
				outcome: "succeeded",
				applyStartedUtc,
				applyVerifiedUtc,
				durationMs,
				reloadOutcome,
				verifiedZeroExclusions: snapshot.VerifiedZeroExclusions,
				detail: $"Committed {validatedChanges.Count} syncable file change(s).",
				cancellationToken)
			.ConfigureAwait(false);

		var auditPersisted = snapshotAudit.Persisted && applyAudit.Persisted;
		var auditErrorMessage = !snapshotAudit.Persisted
			? snapshotAudit.ErrorMessage
			: applyAudit.ErrorMessage;

		_logger.Information(
			"Committed atomic deck apply {ApplyId} backed by snapshot {SnapshotId} ({FileCount} changes, {DurationMs:F1} ms, reload={ReloadOutcome}).",
			applyId,
			snapshot.SnapshotId,
			validatedChanges.Count,
			durationMs,
			reloadOutcome);

		return new DeckApplyResult(
			applyId,
			snapshot.SnapshotId,
			snapshot.SnapshotDirectory,
			validatedChanges.Select(static c => c.NormalizedPath).ToArray(),
			applyStartedUtc,
			applyVerifiedUtc,
			durationMs,
			reloadOutcome,
			VerifiedZeroExclusions: snapshot.VerifiedZeroExclusions,
			AuditPersisted: auditPersisted,
			AuditErrorMessage: auditErrorMessage);
	}

	/// <summary>
	/// Explicitly restores Macro Deck's syncable <c>data/</c> directory from a verified pre-change snapshot
	/// and records an OKR-2 rollback audit entry (INV-3, INV-4, E01-REQ-08).
	/// </summary>
	public async Task<SnapshotRestoreResult> RollbackFromSnapshotAsync(
		string snapshotDirectory,
		CancellationToken cancellationToken = default)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(snapshotDirectory);
		cancellationToken.ThrowIfCancellationRequested();

		await _applyGate.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			var paths = _pathResolver.ResolveAndValidateHostPaths();

			try
			{
				var result = await _snapshotStore
					.RestoreSnapshotAsync(
						snapshotDirectory,
						paths.DataDirectory,
						additionalOrphanRelativePaths: null,
						cancellationToken)
					.ConfigureAwait(false);

				await _auditLogger
					.RecordRollbackAsync(
						operation: "rollback",
						applyId: null,
						result.SnapshotId,
						outcome: "rolled-back",
						verifiedZeroExclusions: result.VerifiedZeroExclusions,
						detail: $"Explicit rollback restored {result.RestoredFileCount} files and removed {result.DeletedOrphanedFileCount} orphaned file(s).",
						cancellationToken)
					.ConfigureAwait(false);

				_logger.Information(
					"Rolled back Macro Deck syncable data from snapshot {SnapshotId} ({RestoredCount} restored, {DeletedCount} orphaned removed).",
					result.SnapshotId,
					result.RestoredFileCount,
					result.DeletedOrphanedFileCount);

				return result;
			}
			catch (Exception ex) when (ex is not OperationCanceledException)
			{
				await _auditLogger
					.RecordRollbackAsync(
						operation: "rollback",
						applyId: null,
						snapshotId: null,
						outcome: "failed",
						verifiedZeroExclusions: false,
						detail: $"Explicit rollback failed ({ex.GetType().Name}).",
						CancellationToken.None)
					.ConfigureAwait(false);
				throw;
			}
		}
		finally
		{
			_applyGate.Release();
		}
	}

	/// <summary>
	/// Scans plugin apply-staging journals on startup and recovers any interrupted or failed applies by
	/// restoring syncable host state from their recorded pre-change snapshots (INV-3, E01-REQ-06, E01-REQ-08).
	/// </summary>
	public async Task<InterruptedApplyRecoveryResult> RecoverInterruptedAppliesAsync(
		CancellationToken cancellationToken = default)
	{
		var (result, _, _) = await RecoverInterruptedAppliesWithAuditAsync(cancellationToken).ConfigureAwait(false);
		return result;
	}

	internal async Task<(InterruptedApplyRecoveryResult Result, bool AnyAuditAttempted, bool AllAuditWritesPersisted)>
		RecoverInterruptedAppliesWithAuditAsync(CancellationToken cancellationToken = default)
	{
		cancellationToken.ThrowIfCancellationRequested();

		await _applyGate.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			var pluginDataDirectory = _pathResolver.TryResolvePluginDataDirectory();
			if (string.IsNullOrWhiteSpace(pluginDataDirectory))
			{
				return (new InterruptedApplyRecoveryResult(0, 0, [], [], []), false, true);
			}

			var stagingRoot = _pathResolver.ResolveApplyStagingRootDirectory();
			if (!Directory.Exists(stagingRoot))
			{
				return (new InterruptedApplyRecoveryResult(0, 0, [], [], []), false, true);
			}

			var stagingDirectories = Directory
				.EnumerateDirectories(stagingRoot)
				.OrderBy(Path.GetFileName, StringComparer.Ordinal)
				.ToArray();

			var parsedJournals = new List<(string StagingDir, string FolderId, ApplyJournal Journal)>();
			var malformedJournals = new List<(string StagingDir, string FolderId, Exception Error)>();

			foreach (var stagingDir in stagingDirectories)
			{
				cancellationToken.ThrowIfCancellationRequested();

				var folderId = Path.GetFileName(stagingDir);
				var journalPath = Path.Combine(stagingDir, JournalFileName);
				if (!File.Exists(journalPath))
				{
					AtomicFileOperations.TryDeleteDirectory(stagingDir);
					continue;
				}

				try
				{
					var journalJson = await File.ReadAllTextAsync(journalPath, cancellationToken).ConfigureAwait(false);
					var journal = JsonSerializer.Deserialize<ApplyJournal>(journalJson, JsonOptions);
					if (journal is null || string.IsNullOrWhiteSpace(journal.ApplyId))
					{
						malformedJournals.Add((stagingDir, folderId, new InvalidDataException("Apply journal is malformed or empty.")));
						continue;
					}

					if (journal.Status is StatusCommitted or StatusRolledBack)
					{
						AtomicFileOperations.TryDeleteDirectory(stagingDir);
						continue;
					}

					parsedJournals.Add((stagingDir, folderId, journal));
				}
				catch (Exception ex) when (ex is not OperationCanceledException)
				{
					malformedJournals.Add((stagingDir, folderId, ex));
				}
			}

			// Process incomplete journals descending by StartedAtUtc so the oldest clean pre-interruption
			// snapshot is restored last and wins if multiple incomplete journals exist.
			parsedJournals.Sort(static (left, right) =>
			{
				var byTime = right.Journal.StartedAtUtc.CompareTo(left.Journal.StartedAtUtc);
				return byTime != 0
					? byTime
					: string.CompareOrdinal(right.FolderId, left.FolderId);
			});

			var recoveredIds = new List<string>();
			var failedIds = new List<string>();
			var failureMessages = new List<string>();
			var anyAuditAttempted = false;
			var allAuditWritesPersisted = true;

			foreach (var (stagingDir, _, journal) in parsedJournals)
			{
				cancellationToken.ThrowIfCancellationRequested();

				try
				{
					if (!string.IsNullOrWhiteSpace(journal.TargetDataDirectory))
					{
						AtomicFileOperations.CleanupTempFiles(
							journal.TargetDataDirectory,
							$".dsv-commit-{journal.ApplyId}-*.tmp");
					}

					var orphanCandidates = journal.Entries
						.Where(static entry => !entry.Delete && !entry.ExistedBeforeApply)
						.Select(static entry => entry.RelativePathUnderData)
						.ToArray();

					var verifiedZeroExclusions = true;
					string recoveryDetail;

					if (journal.Status == StatusStaging && !HasAnyMutatedOrphan(journal.TargetDataDirectory, orphanCandidates))
					{
						recoveryDetail = "Cleaned up interrupted staging journal before host commit began.";
					}
					else
					{
						var restoreResult = await _snapshotStore
							.RestoreSnapshotAsync(
								journal.SnapshotDirectory,
								journal.TargetDataDirectory,
								orphanCandidates,
								cancellationToken)
							.ConfigureAwait(false);

						verifiedZeroExclusions = restoreResult.VerifiedZeroExclusions;
						recoveryDetail =
							$"Recovered interrupted apply by restoring {restoreResult.RestoredFileCount} files and removing {restoreResult.DeletedOrphanedFileCount} orphaned file(s).";
					}

					AtomicFileOperations.TryDeleteDirectory(stagingDir);

					anyAuditAttempted = true;
					var auditResult = await _auditLogger
						.RecordRollbackAsync(
							operation: "startup-recovery",
							journal.ApplyId,
							journal.SnapshotId,
							outcome: "recovered",
							verifiedZeroExclusions,
							detail: recoveryDetail,
							cancellationToken)
						.ConfigureAwait(false);
					if (!auditResult.Persisted)
					{
						allAuditWritesPersisted = false;
					}

					_logger.Information(
						"Recovered interrupted apply {ApplyId} from snapshot {SnapshotId}.",
						journal.ApplyId,
						journal.SnapshotId);

					recoveredIds.Add(journal.ApplyId);
				}
				catch (Exception ex) when (ex is not OperationCanceledException)
				{
					var failureMessage = $"Startup recovery failed for apply '{journal.ApplyId}' ({ex.GetType().Name}).";

					_logger.Error(
						"Startup recovery failed for interrupted apply {ApplyId} (snapshot {SnapshotId}): {ErrorType}.",
						journal.ApplyId,
						journal.SnapshotId,
						ex.GetType().Name);

					anyAuditAttempted = true;
					var auditResult = await _auditLogger
						.RecordRollbackAsync(
							operation: "startup-recovery",
							journal.ApplyId,
							journal.SnapshotId,
							outcome: "failed",
							verifiedZeroExclusions: false,
							detail: failureMessage,
							CancellationToken.None)
						.ConfigureAwait(false);
					if (!auditResult.Persisted)
					{
						allAuditWritesPersisted = false;
					}

					failedIds.Add(journal.ApplyId);
					failureMessages.Add(failureMessage);
				}
			}

			foreach (var (_, folderId, error) in malformedJournals)
			{
				cancellationToken.ThrowIfCancellationRequested();

				var failureMessage = $"Startup recovery failed for apply '{folderId}' ({error.GetType().Name}).";

				_logger.Error(
					"Startup recovery failed for malformed journal {ApplyId}: {ErrorType}.",
					folderId,
					error.GetType().Name);

				anyAuditAttempted = true;
				var auditResult = await _auditLogger
					.RecordRollbackAsync(
						operation: "startup-recovery",
						folderId,
						snapshotId: null,
						outcome: "failed",
						verifiedZeroExclusions: false,
						detail: failureMessage,
						CancellationToken.None)
					.ConfigureAwait(false);
				if (!auditResult.Persisted)
				{
					allAuditWritesPersisted = false;
				}

				failedIds.Add(folderId);
				failureMessages.Add(failureMessage);
			}

			var recoveryResult = new InterruptedApplyRecoveryResult(
				recoveredIds.Count,
				failedIds.Count,
				recoveredIds,
				failedIds,
				failureMessages);

			return (recoveryResult, anyAuditAttempted, allAuditWritesPersisted);
		}
		finally
		{
			_applyGate.Release();
		}
	}

	public void Dispose() => _applyGate.Dispose();

	private async Task EnsureNoUnresolvedApplyJournalsAsync(CancellationToken cancellationToken)
	{
		var pluginDataDirectory = _pathResolver.TryResolvePluginDataDirectory();
		if (string.IsNullOrWhiteSpace(pluginDataDirectory))
		{
			return;
		}

		var stagingRoot = _pathResolver.ResolveApplyStagingRootDirectory();
		if (!Directory.Exists(stagingRoot))
		{
			return;
		}

		var stagingDirectories = Directory
			.EnumerateDirectories(stagingRoot)
			.OrderBy(Path.GetFileName, StringComparer.Ordinal);

		foreach (var stagingDir in stagingDirectories)
		{
			cancellationToken.ThrowIfCancellationRequested();

			var journalPath = Path.Combine(stagingDir, JournalFileName);
			if (!File.Exists(journalPath))
			{
				continue;
			}

			var folderId = Path.GetFileName(stagingDir);
			ApplyJournal? journal;
			try
			{
				var journalJson = await File.ReadAllTextAsync(journalPath, cancellationToken).ConfigureAwait(false);
				journal = JsonSerializer.Deserialize<ApplyJournal>(journalJson, JsonOptions);
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
			{
				throw new DeckApplyFailedException(
					$"Cannot apply deck update while unreadable apply journal '{folderId}' exists. Run recovery first.",
					folderId,
					snapshotId: string.Empty,
					rollbackSucceeded: false,
					ex);
			}

			if (journal is not null && journal.Status is StatusCommitting or StatusRollbackFailed)
			{
				throw new DeckApplyFailedException(
					$"Cannot apply deck update while unresolved interrupted apply journal '{journal.ApplyId}' ({journal.Status}) exists. Run recovery first.",
					journal.ApplyId,
					journal.SnapshotId,
					rollbackSucceeded: false,
					new InvalidOperationException($"Unresolved apply journal '{journal.ApplyId}' has status '{journal.Status}'."));
			}
		}
	}

	private static List<ValidatedChange> ValidateAndNormalizeRequest(StagedDeckUpdateRequest request)
	{
		if (request.Changes is null || request.Changes.Count == 0)
		{
			throw new ArgumentException("At least one staged file change is required.", nameof(request));
		}

		var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		var validated = new List<ValidatedChange>(request.Changes.Count);

		foreach (var change in request.Changes)
		{
			ArgumentNullException.ThrowIfNull(change);

			if (!HostExclusionPolicy.IsSyncableDataRelativePath(change.RelativePathUnderData))
			{
				throw new UnsafeHostPathException(
					$"Staged update path '{change.RelativePathUnderData}' violates INV-4 syncable path rules.");
			}

			var normalizedPath = HostExclusionPolicy.NormalizeRelativePath(change.RelativePathUnderData);
			if (!seenPaths.Add(normalizedPath))
			{
				throw new ArgumentException(
					$"Staged deck update contains duplicate target path '{normalizedPath}'.",
					nameof(request));
			}

			if (!change.Delete)
			{
				if (change.Content is null)
				{
					throw new ArgumentException(
						$"Staged write change for '{normalizedPath}' must supply file content.",
						nameof(request));
				}

				if (HostExclusionPolicy.IsTextInspectableFile(normalizedPath))
				{
					var text = Utf8NoBom.GetString(change.Content.Value.Span);
					if (HostExclusionPolicy.ContainsSensitiveContent(text))
					{
						throw new SnapshotLeakDetectedException(
							$"Staged content for '{normalizedPath}' matched a forbidden secret pattern (INV-4).");
					}
				}
			}

			validated.Add(new ValidatedChange(normalizedPath, change));
		}

		validated.Sort(static (left, right) => string.CompareOrdinal(left.NormalizedPath, right.NormalizedPath));
		return validated;
	}

	private static async Task ValidateStagedProfilesAsync(
		IReadOnlyList<ValidatedChange> changes,
		CancellationToken cancellationToken)
	{
		foreach (var item in changes)
		{
			if (item.Change.Delete)
			{
				continue;
			}

			if (!IsTopLevelProfileJson(item.NormalizedPath))
			{
				continue;
			}

			await HostSchemaGuard
				.ValidateProfileJsonAsync(item.Change.Content!.Value, Path.GetFileName(item.NormalizedPath), cancellationToken)
				.ConfigureAwait(false);
		}
	}

	private static bool IsTopLevelProfileJson(string normalizedRelativePath)
	{
		if (!normalizedRelativePath.StartsWith("profiles/", StringComparison.OrdinalIgnoreCase)
			|| !normalizedRelativePath.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
		{
			return false;
		}

		var remainder = normalizedRelativePath["profiles/".Length..];
		return !remainder.Contains('/', StringComparison.Ordinal);
	}

	private static bool HasAnyMutatedOrphan(string targetDataDirectory, IReadOnlyList<string> orphanCandidates)
	{
		if (string.IsNullOrWhiteSpace(targetDataDirectory) || !Directory.Exists(targetDataDirectory))
		{
			return false;
		}

		foreach (var candidate in orphanCandidates)
		{
			if (!HostExclusionPolicy.IsSyncableDataRelativePath(candidate))
			{
				continue;
			}

			var fullPath = AtomicFileOperations.ResolveSyncableDestinationPath(targetDataDirectory, candidate);
			if (File.Exists(fullPath))
			{
				return true;
			}
		}

		return false;
	}

	private static async Task WriteJournalAsync(
		string journalPath,
		ApplyJournal journal,
		CancellationToken cancellationToken)
	{
		var json = JsonSerializer.Serialize(journal, JsonOptions);
		var bytes = Utf8NoBom.GetBytes(json);
		await AtomicFileOperations
			.WriteBytesAtomicallyAsync(journalPath, bytes, "journal", cancellationToken)
			.ConfigureAwait(false);
	}

	private static async Task TryWriteJournalAsync(string journalPath, ApplyJournal journal)
	{
		try
		{
			await WriteJournalAsync(journalPath, journal, CancellationToken.None).ConfigureAwait(false);
		}
		catch (IOException)
		{
		}
		catch (UnauthorizedAccessException)
		{
		}
	}

	private static string? SanitizeOptionalText(string? value)
	{
		if (string.IsNullOrWhiteSpace(value))
		{
			return null;
		}

		var trimmed = value.Trim();
		return HostExclusionPolicy.ContainsSensitiveContent(trimmed) ? "[redacted]" : trimmed;
	}

	private sealed record ValidatedChange(string NormalizedPath, StagedFileChange Change);
}
