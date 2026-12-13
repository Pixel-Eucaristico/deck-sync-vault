using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Serilog;

namespace DeckSyncVault.Plugin.HostStorage;

/// <summary>
/// Structured audit and latency telemetry entry written to Serilog and <c>audit/sync-audit.jsonl</c>
/// (E01-REQ-07 / OKR-1, E01-REQ-08 / OKR-2, INV-4).
/// </summary>
public sealed record SyncAuditRecord(
	string Operation,
	string Outcome,
	DateTimeOffset RecordedAtUtc,
	string? SnapshotId,
	string? ApplyId,
	bool VerifiedZeroExclusions,
	DateTimeOffset? ApplyStartedUtc = null,
	DateTimeOffset? ApplyVerifiedUtc = null,
	double? DurationMs = null,
	string? ReloadOutcome = null,
	string? Detail = null,
	string? ProviderId = null,
	string? HostSchemaVersion = null,
	DateTimeOffset? RestoreStartUtc = null,
	DateTimeOffset? RestoreVerifiedUtc = null,
	int? RestoredItemCount = null,
	bool? IntegrityVerified = null,
	string? RollbackOutcome = null,
	DateTimeOffset? EditDetectedUtc = null,
	DateTimeOffset? PeerAckUtc = null,
	int? ConflictCount = null,
	long? SuppressedLoopCount = null);

/// <summary>
/// Outcome of attempting to persist a secret-free audit record to <c>audit/sync-audit.jsonl</c>.
/// </summary>
public sealed record AuditWriteResult(
	bool Persisted,
	string? AuditFilePath,
	string? ErrorMessage);

/// <summary>
/// Writes secret-scanned OKR-1 apply latency and OKR-2 snapshot/rollback audit records to Serilog
/// and <c>MACRO_DECK_PLUGIN_DATA_DIRECTORY/audit/sync-audit.jsonl</c>.
/// </summary>
public sealed class SyncAuditLogger : IDisposable
{
	private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

	private static readonly JsonSerializerOptions JsonOptions = new()
	{
		PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
		DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
		WriteIndented = false,
	};

	private readonly HostPathResolver _pathResolver;
	private readonly TimeProvider _timeProvider;
	private readonly ILogger _logger;
	private readonly SemaphoreSlim _gate = new(1, 1);

	public SyncAuditLogger(
		HostPathResolver pathResolver,
		TimeProvider timeProvider,
		ILogger logger)
	{
		_pathResolver = pathResolver;
		_timeProvider = timeProvider;
		_logger = logger.ForContext<SyncAuditLogger>();
	}

	/// <summary>
	/// Records a pre-change snapshot audit entry (E01-REQ-08 / OKR-2).
	/// </summary>
	public Task<AuditWriteResult> RecordSnapshotAsync(
		string? snapshotId,
		string outcome,
		bool verifiedZeroExclusions,
		string? detail = null,
		CancellationToken cancellationToken = default)
	{
		var record = new SyncAuditRecord(
			Operation: "snapshot",
			Outcome: outcome,
			RecordedAtUtc: _timeProvider.GetUtcNow().ToUniversalTime(),
			SnapshotId: snapshotId,
			ApplyId: null,
			VerifiedZeroExclusions: verifiedZeroExclusions,
			Detail: detail);

		return WriteRecordAsync(record, cancellationToken);
	}

	/// <summary>
	/// Records an apply latency and reload-outcome telemetry entry (E01-REQ-07 / OKR-1).
	/// </summary>
	public Task<AuditWriteResult> RecordApplyAsync(
		string applyId,
		string snapshotId,
		string outcome,
		DateTimeOffset applyStartedUtc,
		DateTimeOffset applyVerifiedUtc,
		double durationMs,
		ApplyReloadOutcome reloadOutcome,
		bool verifiedZeroExclusions,
		string? detail = null,
		CancellationToken cancellationToken = default)
	{
		var record = new SyncAuditRecord(
			Operation: "apply",
			Outcome: outcome,
			RecordedAtUtc: _timeProvider.GetUtcNow().ToUniversalTime(),
			SnapshotId: snapshotId,
			ApplyId: applyId,
			VerifiedZeroExclusions: verifiedZeroExclusions,
			ApplyStartedUtc: applyStartedUtc.ToUniversalTime(),
			ApplyVerifiedUtc: applyVerifiedUtc.ToUniversalTime(),
			DurationMs: Math.Round(Math.Max(0, durationMs), 3),
			ReloadOutcome: FormatReloadOutcome(reloadOutcome),
			Detail: detail);

		return WriteRecordAsync(record, cancellationToken);
	}

	/// <summary>
	/// Records a rollback or startup crash-recovery audit entry (E01-REQ-08 / OKR-2).
	/// </summary>
	public Task<AuditWriteResult> RecordRollbackAsync(
		string operation,
		string? applyId,
		string? snapshotId,
		string outcome,
		bool verifiedZeroExclusions,
		string? detail = null,
		CancellationToken cancellationToken = default)
	{
		var record = new SyncAuditRecord(
			Operation: operation,
			Outcome: outcome,
			RecordedAtUtc: _timeProvider.GetUtcNow().ToUniversalTime(),
			SnapshotId: snapshotId,
			ApplyId: applyId,
			VerifiedZeroExclusions: verifiedZeroExclusions,
			ReloadOutcome: outcome is "rolled-back" or "recovered" ? "rollback-restored" : null,
			Detail: detail);

		return WriteRecordAsync(record, cancellationToken);
	}

	/// <summary>
	/// Records an off-machine encrypted backup push audit entry (E02-REQ-06, INV-4).
	/// </summary>
	public Task<AuditWriteResult> RecordBackupPushAsync(
		string providerId,
		string? snapshotId,
		string? hostSchemaVersion,
		string outcome,
		DateTimeOffset startedUtc,
		DateTimeOffset completedUtc,
		bool verifiedZeroExclusions,
		string? detail = null,
		CancellationToken cancellationToken = default)
	{
		var durationMs = Math.Max(0, (completedUtc.ToUniversalTime() - startedUtc.ToUniversalTime()).TotalMilliseconds);
		var record = new SyncAuditRecord(
			Operation: "backup-push",
			Outcome: outcome,
			RecordedAtUtc: _timeProvider.GetUtcNow().ToUniversalTime(),
			SnapshotId: snapshotId,
			ApplyId: null,
			VerifiedZeroExclusions: verifiedZeroExclusions,
			ApplyStartedUtc: startedUtc.ToUniversalTime(),
			ApplyVerifiedUtc: completedUtc.ToUniversalTime(),
			DurationMs: Math.Round(durationMs, 3),
			ReloadOutcome: null,
			Detail: detail,
			ProviderId: providerId,
			HostSchemaVersion: hostSchemaVersion);

		return WriteRecordAsync(record, cancellationToken);
	}

	/// <summary>
	/// Records an off-machine backup restore timing and SHA-256 verification telemetry entry (E02-REQ-09 / OKR-3, CM-2).
	/// </summary>
	public Task<AuditWriteResult> RecordBackupRestoreAsync(
		string providerId,
		string? snapshotId,
		string? hostSchemaVersion,
		string outcome,
		DateTimeOffset restoreStartUtc,
		DateTimeOffset restoreVerifiedUtc,
		int restoredItemCount,
		bool integrityVerified,
		bool verifiedZeroExclusions,
		string? rollbackOutcome = null,
		string? detail = null,
		CancellationToken cancellationToken = default)
	{
		var durationMs = Math.Max(0, (restoreVerifiedUtc.ToUniversalTime() - restoreStartUtc.ToUniversalTime()).TotalMilliseconds);
		var record = new SyncAuditRecord(
			Operation: "backup-restore",
			Outcome: outcome,
			RecordedAtUtc: _timeProvider.GetUtcNow().ToUniversalTime(),
			SnapshotId: snapshotId,
			ApplyId: null,
			VerifiedZeroExclusions: verifiedZeroExclusions,
			DurationMs: Math.Round(durationMs, 3),
			ReloadOutcome: outcome == "succeeded" ? "restart-confirmation-required" : null,
			Detail: detail,
			ProviderId: providerId,
			HostSchemaVersion: hostSchemaVersion,
			RestoreStartUtc: restoreStartUtc.ToUniversalTime(),
			RestoreVerifiedUtc: restoreVerifiedUtc.ToUniversalTime(),
			RestoredItemCount: restoredItemCount,
			IntegrityVerified: integrityVerified,
			RollbackOutcome: rollbackOutcome);

		return WriteRecordAsync(record, cancellationToken);
	}

	/// <summary>
	/// Records a direct LAN peer sync timing and loop-suppression telemetry entry (E04-REQ-08 / OKR-1, CM-1).
	/// </summary>
	public Task<AuditWriteResult> RecordLanSyncAsync(
		string outcome,
		string batchId,
		string originPeerId,
		string? manifestSha256,
		DateTimeOffset editDetectedUtc,
		DateTimeOffset peerAckUtc,
		int conflictCount,
		long suppressedLoopCount,
		bool verifiedZeroExclusions,
		string? detail = null,
		CancellationToken cancellationToken = default)
	{
		var durationMs = Math.Max(0, (peerAckUtc.ToUniversalTime() - editDetectedUtc.ToUniversalTime()).TotalMilliseconds);
		var record = new SyncAuditRecord(
			Operation: "lan-sync",
			Outcome: outcome,
			RecordedAtUtc: _timeProvider.GetUtcNow().ToUniversalTime(),
			SnapshotId: manifestSha256,
			ApplyId: batchId,
			VerifiedZeroExclusions: verifiedZeroExclusions,
			DurationMs: Math.Round(durationMs, 3),
			Detail: detail,
			ProviderId: originPeerId,
			EditDetectedUtc: editDetectedUtc.ToUniversalTime(),
			PeerAckUtc: peerAckUtc.ToUniversalTime(),
			ConflictCount: conflictCount,
			SuppressedLoopCount: suppressedLoopCount);

		return WriteRecordAsync(record, cancellationToken);
	}

	/// <summary>
	/// Scans, logs to Serilog, and appends a single JSONL audit entry to <c>audit/sync-audit.jsonl</c>.
	/// Throws <see cref="SnapshotLeakDetectedException"/> if the payload matches any INV-4 secret pattern.
	/// </summary>
	public async Task<AuditWriteResult> WriteRecordAsync(
		SyncAuditRecord record,
		CancellationToken cancellationToken = default)
	{
		ArgumentNullException.ThrowIfNull(record);

		if (ContainsSensitiveField(record))
		{
			throw new SnapshotLeakDetectedException(
				$"Audit record for operation '{record.Operation}' matched a forbidden secret pattern (INV-4).");
		}

		var jsonLine = JsonSerializer.Serialize(record, JsonOptions);
		if (HostExclusionPolicy.ContainsSensitiveContent(jsonLine))
		{
			throw new SnapshotLeakDetectedException(
				$"Audit record for operation '{record.Operation}' matched a forbidden secret pattern (INV-4).");
		}

		EmitSerilogTelemetry(record);

		string? auditFilePath = null;
		await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			auditFilePath = _pathResolver.ResolveAuditLogFilePath();
			var auditDirectory = Path.GetDirectoryName(auditFilePath);
			if (!string.IsNullOrEmpty(auditDirectory))
			{
				Directory.CreateDirectory(auditDirectory);
			}

			await using var stream = new FileStream(
				auditFilePath,
				FileMode.Append,
				FileAccess.Write,
				FileShare.Read);

			var lineBytes = Utf8NoBom.GetBytes(jsonLine + "\n");
			await stream.WriteAsync(lineBytes, cancellationToken).ConfigureAwait(false);
			await stream.FlushAsync(cancellationToken).ConfigureAwait(false);

			return new AuditWriteResult(Persisted: true, AuditFilePath: auditFilePath, ErrorMessage: null);
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			throw;
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
		{
			var sanitizedError = SanitizeErrorMessage(ex);
			_logger.Error(
				"Failed to persist sync audit JSONL record for {Operation} ({Outcome}): {ErrorType} - {ErrorMessage}.",
				record.Operation,
				record.Outcome,
				ex.GetType().Name,
				sanitizedError);

			return new AuditWriteResult(
				Persisted: false,
				AuditFilePath: auditFilePath,
				ErrorMessage: sanitizedError);
		}
		finally
		{
			_gate.Release();
		}
	}

	internal static string FormatReloadOutcome(ApplyReloadOutcome outcome) => outcome switch
	{
		ApplyReloadOutcome.PendingHostCheck => "pending-host-check",
		ApplyReloadOutcome.LiveReloaded => "live-reloaded",
		ApplyReloadOutcome.RestartConfirmationRequired => "restart-confirmation-required",
		ApplyReloadOutcome.RolledBack => "rollback-restored",
		ApplyReloadOutcome.NotApplicable => "not-applicable",
		_ => "unknown",
	};

	private void EmitSerilogTelemetry(SyncAuditRecord record)
	{
		if (record.EditDetectedUtc.HasValue && record.PeerAckUtc.HasValue)
		{
			_logger.Information(
				"LAN sync telemetry {Operation} {Outcome}: BatchId={ApplyId} Peer={ProviderId} edit_detected_utc={EditDetectedUtc:O} peer_ack_utc={PeerAckUtc:O} DurationMs={DurationMs} ConflictCount={ConflictCount} SuppressedLoopCount={SuppressedLoopCount} VerifiedZeroExclusions={VerifiedZeroExclusions} RecordedAtUtc={RecordedAtUtc:O}.",
				record.Operation,
				record.Outcome,
				record.ApplyId,
				record.ProviderId,
				record.EditDetectedUtc.Value,
				record.PeerAckUtc.Value,
				record.DurationMs,
				record.ConflictCount,
				record.SuppressedLoopCount,
				record.VerifiedZeroExclusions,
				record.RecordedAtUtc);
			return;
		}

		if (record.RestoreStartUtc.HasValue && record.RestoreVerifiedUtc.HasValue)
		{
			_logger.Information(
				"Restore telemetry {Operation} {Outcome}: ProviderId={ProviderId} SnapshotId={SnapshotId} restore_start_utc={RestoreStartUtc:O} restore_verified_utc={RestoreVerifiedUtc:O} DurationMs={DurationMs} RestoredItemCount={RestoredItemCount} IntegrityVerified={IntegrityVerified} RollbackOutcome={RollbackOutcome} VerifiedZeroExclusions={VerifiedZeroExclusions} RecordedAtUtc={RecordedAtUtc:O}.",
				record.Operation,
				record.Outcome,
				record.ProviderId,
				record.SnapshotId,
				record.RestoreStartUtc.Value,
				record.RestoreVerifiedUtc.Value,
				record.DurationMs,
				record.RestoredItemCount,
				record.IntegrityVerified,
				record.RollbackOutcome,
				record.VerifiedZeroExclusions,
				record.RecordedAtUtc);
			return;
		}

		if (record.ApplyStartedUtc.HasValue && record.ApplyVerifiedUtc.HasValue)
		{
			_logger.Information(
				"Sync telemetry {Operation} {Outcome}: ApplyId={ApplyId} SnapshotId={SnapshotId} ApplyStartedUtc={ApplyStartedUtc:O} ApplyVerifiedUtc={ApplyVerifiedUtc:O} DurationMs={DurationMs} ReloadOutcome={ReloadOutcome} VerifiedZeroExclusions={VerifiedZeroExclusions} RecordedAtUtc={RecordedAtUtc:O}.",
				record.Operation,
				record.Outcome,
				record.ApplyId,
				record.SnapshotId,
				record.ApplyStartedUtc.Value,
				record.ApplyVerifiedUtc.Value,
				record.DurationMs,
				record.ReloadOutcome,
				record.VerifiedZeroExclusions,
				record.RecordedAtUtc);
			return;
		}

		_logger.Information(
			"Sync audit {Operation} {Outcome}: SnapshotId={SnapshotId} ApplyId={ApplyId} VerifiedZeroExclusions={VerifiedZeroExclusions} RecordedAtUtc={RecordedAtUtc:O}.",
			record.Operation,
			record.Outcome,
			record.SnapshotId,
			record.ApplyId,
			record.VerifiedZeroExclusions,
			record.RecordedAtUtc);
	}

	private static bool ContainsSensitiveField(SyncAuditRecord record) =>
		HasSensitiveValue(record.Operation)
		|| HasSensitiveValue(record.Outcome)
		|| HasSensitiveValue(record.SnapshotId)
		|| HasSensitiveValue(record.ApplyId)
		|| HasSensitiveValue(record.ReloadOutcome)
		|| HasSensitiveValue(record.Detail)
		|| HasSensitiveValue(record.ProviderId)
		|| HasSensitiveValue(record.HostSchemaVersion)
		|| HasSensitiveValue(record.RollbackOutcome);

	private static bool HasSensitiveValue(string? value) =>
		!string.IsNullOrEmpty(value) && HostExclusionPolicy.ContainsSensitiveContent(value);

	private static string SanitizeErrorMessage(Exception ex)
	{
		var message = ex.Message;
		if (string.IsNullOrWhiteSpace(message) || HostExclusionPolicy.ContainsSensitiveContent(message))
		{
			return $"Audit storage write failed ({ex.GetType().Name}).";
		}

		return message;
	}

	public void Dispose() => _gate.Dispose();
}
