using DeckSyncVault.Plugin.Backups;
using DeckSyncVault.Plugin.HostStorage;
using DeckSyncVault.Plugin.Snapshots;
using MacroDeck.Localization;
using MacroDeck.Sdk;
using MacroDeck.Sdk.Actions;
using MacroDeck.Sdk.Notifications;
using Serilog;

namespace DeckSyncVault.Plugin.Integration;

/// <summary>
/// Downloads, decrypts, verifies SHA-256 digests, captures a pre-restore snapshot (INV-1),
/// and restores a chosen encrypted Google Drive snapshot live via <c>macrodeck-mcp/1</c> with zero restart
/// (INV-3, INV-4, INV-5, INV-7, OKR-3).
/// </summary>
public sealed class RestoreGoogleDriveBackupAction : IActionDefinition
{
	public const string ActionId = "restore-google-drive-backup";
	public const string SnapshotIdParameter = "snapshotId";
	public const string RecoveryKeyParameter = "recoveryKey";

	private readonly GoogleDriveBackupStoreProvider _driveProvider;
	private readonly GoogleDriveBackupCredentials _driveCredentials;
	private readonly BackupRestoreCoordinator _restoreCoordinator;
	private readonly IHostSessionBridge? _sessionBridge;
	private readonly ILogger _logger;

	internal RestoreGoogleDriveBackupAction(
		GoogleDriveBackupStoreProvider driveProvider,
		GoogleDriveBackupCredentials driveCredentials,
		BackupRestoreCoordinator restoreCoordinator,
		IHostSessionBridge? sessionBridge,
		ILogger logger)
	{
		_driveProvider = driveProvider ?? throw new ArgumentNullException(nameof(driveProvider));
		_driveCredentials = driveCredentials ?? throw new ArgumentNullException(nameof(driveCredentials));
		_restoreCoordinator = restoreCoordinator ?? throw new ArgumentNullException(nameof(restoreCoordinator));
		_sessionBridge = sessionBridge;
		_logger = (logger ?? throw new ArgumentNullException(nameof(logger))).ForContext<RestoreGoogleDriveBackupAction>();
	}

	public string Id => ActionId;

	public LocalizedText Name => Strings.Actions.RestoreGoogleDriveBackup.Name();

	public LocalizedText Description => Strings.Actions.RestoreGoogleDriveBackup.Description();

	public ActionRiskCategory RiskCategory => ActionRiskCategory.Network;

	public IReadOnlyList<ActionParameter> Parameters { get; } =
	[
		ActionParameter.Text(
			SnapshotIdParameter,
			label: Strings.Actions.RestoreGitHubBackup.SnapshotId.Label(),
			description: Strings.Actions.RestoreGoogleDriveBackup.SnapshotId.Description(),
			placeholder: Strings.Actions.RestoreGitHubBackup.SnapshotId.Placeholder(),
			required: false),
		ActionParameter.Secret(
			RecoveryKeyParameter,
			label: Strings.Actions.RestoreGitHubBackup.RecoveryKey.Label(),
			description: Strings.Actions.RestoreGitHubBackup.RecoveryKey.Description(),
			required: false),
	];

	public MacroDeckPlatform Platforms => MacroDeckPlatform.All;

	public IActionExecutor CreateExecutor() =>
		new Executor(_driveProvider, _driveCredentials, _restoreCoordinator, _sessionBridge, _logger);

	private sealed class Executor(
		GoogleDriveBackupStoreProvider driveProvider,
		GoogleDriveBackupCredentials driveCredentials,
		BackupRestoreCoordinator restoreCoordinator,
		IHostSessionBridge? sessionBridge,
		ILogger logger) : IActionExecutor
	{
		public async Task<ActionResult> ExecuteAsync(ActionExecutionContext context)
		{
			var snapshotId = context.Parameters.TryGetValue(SnapshotIdParameter, out var idVal)
				? idVal?.ToString()
				: null;
			var recoveryKeyOverride = context.Parameters.TryGetValue(RecoveryKeyParameter, out var keyVal)
				? keyVal?.ToString()
				: null;

			try
			{
				var outcome = await restoreCoordinator
					.RestoreFromProviderAsync(
						driveProvider,
						driveCredentials.Current?.OwnerRecoveryKey,
						snapshotId,
						recoveryKeyOverride,
						context.CancellationToken)
					.ConfigureAwait(false);

				var auditPersisted = outcome.AuditWrite.Persisted && (outcome.ApplyResult?.AuditPersisted ?? true);
				if (!auditPersisted)
				{
					sessionBridge?.ReportAuditLogFailure();
					return ActionResult.Failed(ActionErrorCodes.ProviderError, Strings.Errors.AuditWriteFailed());
				}

				sessionBridge?.ClearAuditLogFailure();

				if (sessionBridge is not null)
				{
					await sessionBridge.NotifyUserAsync(
						Strings.Actions.RestoreGoogleDriveBackup.Name(),
						Strings.Notifications.RestoreCompleted(),
						NotificationSeverity.Success,
						context.CancellationToken).ConfigureAwait(false);
				}

				return ActionResult.Success();
			}
			catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (HostApiNotConfiguredException ex)
			{
				logger.Warning("Google Drive restore aborted because local Macro Deck API is not configured: {Message}", ex.Message);
				return ActionResult.Failed(ActionErrorCodes.NotConfigured, Strings.Errors.LocalApiNotConfigured());
			}
			catch (HostApiUnavailableException ex)
			{
				logger.Warning("Google Drive restore aborted because local Macro Deck API is unavailable: {Message}", ex.Message);
				return ActionResult.Failed(ActionErrorCodes.Unavailable, Strings.Errors.LocalApiUnavailable());
			}
			catch (HostVersionMismatchException ex)
			{
				logger.Error("Google Drive restore aborted due to host contract mismatch: {Message}", ex.Message);
				return ActionResult.Failed(ActionErrorCodes.Unavailable, Strings.Errors.HostVersionMismatch());
			}
			catch (SnapshotDecryptionException)
			{
				logger.Warning("Google Drive restore failed authenticated decryption (wrong recovery key or tampered envelope).");
				return ActionResult.Failed(ActionErrorCodes.ProviderError, Strings.Errors.RestoreDecryptionFailed());
			}
			catch (SnapshotFormatException ex)
			{
				logger.Error("Google Drive restore failed integrity or format validation: {Message}", ex.Message);
				return ActionResult.Failed(ActionErrorCodes.ProviderError, Strings.Errors.RestoreIntegrityFailed());
			}
			catch (SnapshotLeakDetectedException ex)
			{
				logger.Error("Google Drive restore rejected due to INV-4 exclusion verification: {Message}", ex.Message);
				return ActionResult.Failed(ActionErrorCodes.ProviderError, Strings.Errors.SnapshotVerificationFailed());
			}
			catch (DeckApplyFailedException ex)
			{
				if (ex.RollbackSucceeded)
				{
					logger.Error(
						"Google Drive restore apply {ApplyId} was interrupted and rolled back cleanly to snapshot {SnapshotId}.",
						ex.ApplyId,
						ex.SnapshotId);
					return ActionResult.Failed(ActionErrorCodes.ProviderError, Strings.Errors.ApplyRolledBack());
				}

				logger.Error(
					"Google Drive restore apply {ApplyId} failed and rollback from snapshot {SnapshotId} also failed.",
					ex.ApplyId,
					ex.SnapshotId);
				return ActionResult.Failed(ActionErrorCodes.ProviderError, Strings.Errors.ApplyRollbackFailed());
			}
			catch (BackupStoreException ex)
			{
				logger.Warning("Google Drive restore failed with provider code {ErrorCode}.", ex.ErrorCode);
				return ex.ErrorCode switch
				{
					"not-configured" => ActionResult.Failed(ActionErrorCodes.NotConfigured, Strings.Errors.GoogleDriveNotConfigured()),
					"snapshot-not-found" => ActionResult.Failed(ActionErrorCodes.NotFound, Strings.Errors.GoogleDriveSnapshotNotFound()),
					"reauth-required" or "forbidden" => ActionResult.Failed(ActionErrorCodes.ProviderError, Strings.Errors.GoogleDriveReauthRequired()),
					"rate-limited" => ActionResult.Failed(ActionErrorCodes.Unavailable, Strings.Errors.GoogleDriveRateLimited()),
					_ => ActionResult.Failed(ActionErrorCodes.ProviderError, Strings.Errors.GoogleDriveRestoreFailed()),
				};
			}
		}
	}
}
