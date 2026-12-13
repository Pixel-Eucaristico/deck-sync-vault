using DeckSyncVault.Plugin.HostStorage;
using DeckSyncVault.Plugin.Snapshots;
using Serilog;

namespace DeckSyncVault.Plugin.Backups;

/// <summary>
/// Result of executing an end-to-end encrypted backup push to an off-machine provider (E02-REQ-05, E02-REQ-06).
/// </summary>
public sealed record BackupPushOutcome(
	BackupUploadResult Upload,
	AuditWriteResult AuditWrite,
	DateTimeOffset StartedUtc,
	DateTimeOffset CompletedUtc,
	double DurationMs);

/// <summary>
/// Coordinates schema-guarded snapshot packaging (INV-5), AES-256-GCM sealing (INV-7),
/// off-machine transfer via <see cref="IBackupStoreProvider"/>, and zero-leak UTC audit logging (E02-REQ-06, INV-4).
/// </summary>
public sealed class GitHubBackupCoordinator
{
	private readonly CanonicalSnapshotPackager _packager;
	private readonly SnapshotEnvelopeCipher _cipher;
	private readonly IBackupStoreProvider _backupStore;
	private readonly GitHubBackupCredentials _credentials;
	private readonly SyncAuditLogger _auditLogger;
	private readonly TimeProvider _timeProvider;
	private readonly ILogger _logger;

	public GitHubBackupCoordinator(
		CanonicalSnapshotPackager packager,
		SnapshotEnvelopeCipher cipher,
		IBackupStoreProvider backupStore,
		GitHubBackupCredentials credentials,
		SyncAuditLogger auditLogger,
		TimeProvider timeProvider,
		ILogger logger)
	{
		_packager = packager ?? throw new ArgumentNullException(nameof(packager));
		_cipher = cipher ?? throw new ArgumentNullException(nameof(cipher));
		_backupStore = backupStore ?? throw new ArgumentNullException(nameof(backupStore));
		_credentials = credentials ?? throw new ArgumentNullException(nameof(credentials));
		_auditLogger = auditLogger ?? throw new ArgumentNullException(nameof(auditLogger));
		_timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
		_logger = (logger ?? throw new ArgumentNullException(nameof(logger))).ForContext<GitHubBackupCoordinator>();
	}

	/// <summary>
	/// Captures, encrypts, and uploads a dated snapshot to the configured private GitHub repository
	/// while recording secret-free UTC audit telemetry for both successes and failures.
	/// </summary>
	public async Task<BackupPushOutcome> PushBackupAsync(
		string? reason = null,
		CancellationToken cancellationToken = default)
	{
		var startedUtc = _timeProvider.GetUtcNow().ToUniversalTime();
		var config = _credentials.Current;
		if (config is null)
		{
			await _auditLogger
				.RecordBackupPushAsync(
					providerId: _backupStore.ProviderId,
					snapshotId: null,
					hostSchemaVersion: null,
					outcome: "failed",
					startedUtc: startedUtc,
					completedUtc: _timeProvider.GetUtcNow().ToUniversalTime(),
					verifiedZeroExclusions: true,
					detail: "Backup push aborted: GitHub backup is not configured.",
					cancellationToken: CancellationToken.None)
				.ConfigureAwait(false);

			throw new BackupStoreException(_backupStore.ProviderId, "not-configured", "GitHub backup is not configured.");
		}

		string? snapshotId = null;
		string? hostSchemaVersion = null;
		try
		{
			var snapshot = await _packager
				.CaptureFromHostAsync(config.OriginHostId, reason ?? "github-backup", cancellationToken)
				.ConfigureAwait(false);

			snapshotId = snapshot.Manifest.SnapshotId;
			hostSchemaVersion = snapshot.Manifest.HostSchemaVersion;

			var envelope = _cipher.Seal(snapshot, config.OwnerRecoveryKey);
			var serializedBytes = SnapshotEnvelopeCipher.SerializeEnvelope(envelope);

			var upload = await _backupStore
				.UploadSnapshotAsync(envelope, serializedBytes, cancellationToken)
				.ConfigureAwait(false);

			var completedUtc = _timeProvider.GetUtcNow().ToUniversalTime();
			var durationMs = Math.Max(0, (completedUtc - startedUtc).TotalMilliseconds);

			var auditWrite = await _auditLogger
				.RecordBackupPushAsync(
					providerId: _backupStore.ProviderId,
					snapshotId: snapshotId,
					hostSchemaVersion: hostSchemaVersion,
					outcome: "succeeded",
					startedUtc: startedUtc,
					completedUtc: completedUtc,
					verifiedZeroExclusions: true,
					detail: $"Pushed encrypted snapshot ({snapshot.Items.Count} files, {serializedBytes.Length} encrypted bytes) to {config.FullRepositoryName}.",
					cancellationToken: cancellationToken)
				.ConfigureAwait(false);

			_logger.Information(
				"GitHub backup push succeeded for snapshot {SnapshotId} ({FileCount} files, {DurationMs} ms).",
				snapshotId,
				snapshot.Items.Count,
				Math.Round(durationMs, 1));

			return new BackupPushOutcome(upload, auditWrite, startedUtc, completedUtc, durationMs);
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			throw;
		}
		catch (Exception ex)
		{
			var completedUtc = _timeProvider.GetUtcNow().ToUniversalTime();
			var verifiedZeroExclusions = ex is not SnapshotLeakDetectedException;
			var errorCode = ex is BackupStoreException bse ? bse.ErrorCode : ex.GetType().Name;

			await _auditLogger
				.RecordBackupPushAsync(
					providerId: _backupStore.ProviderId,
					snapshotId: snapshotId,
					hostSchemaVersion: hostSchemaVersion,
					outcome: "failed",
					startedUtc: startedUtc,
					completedUtc: completedUtc,
					verifiedZeroExclusions: verifiedZeroExclusions,
					detail: $"Backup push failed ({errorCode}).",
					cancellationToken: CancellationToken.None)
				.ConfigureAwait(false);

			throw;
		}
	}
}
