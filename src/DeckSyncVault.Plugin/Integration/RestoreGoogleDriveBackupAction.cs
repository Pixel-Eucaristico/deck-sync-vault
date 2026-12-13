using DeckSyncVault.Plugin.Backups;
using DeckSyncVault.Plugin.HostStorage;
using DeckSyncVault.Plugin.Snapshots;
using MacroDeck.Localization;
using MacroDeck.Plugin.Hosting.Transport;
using MacroDeck.Sdk;
using MacroDeck.Sdk.Actions;
using MacroDeck.Sdk.Notifications;
using Serilog;

namespace DeckSyncVault.Plugin.Integration;

/// <summary>
/// Downloads, decrypts, verifies SHA-256 digests, captures a pre-restore snapshot (INV-1),
/// atomically restores a chosen encrypted Google Drive snapshot (INV-3, INV-4, INV-5, INV-7),
/// records OKR-3 timing telemetry, and requests owner restart confirmation (AD-3).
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

	public ActionRiskCategory RiskCategory => ActionRiskCategory.Files;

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
				}
				else
				{
					sessionBridge?.ClearAuditLogFailure();
				}

				var applyId = outcome.ApplyResult?.ApplyId ?? "no-op";
				var preRestoreSnapshotId = outcome.ApplyResult?.SnapshotId ?? outcome.Descriptor.SnapshotId;
				sessionBridge?.ReportRestartRequired(applyId, preRestoreSnapshotId);
				await TryShowRestartConfirmationDialogAsync(context.CancellationToken).ConfigureAwait(false);

				if (!auditPersisted)
				{
					return ActionResult.Failed(ActionErrorCodes.ProviderError, Strings.Errors.AuditWriteFailed());
				}

				return ActionResult.Accepted(Strings.Status.RestoreRestartRequired());
			}
			catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (HostDataNotFoundException ex)
			{
				logger.Warning("Google Drive restore aborted because host data was missing: {Message}", ex.Message);
				return ActionResult.Failed(ActionErrorCodes.NotFound, Strings.Errors.HostDataMissing());
			}
			catch (HostVersionMismatchException ex)
			{
				logger.Error("Google Drive restore aborted due to host version mismatch: {Message}", ex.Message);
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
				sessionBridge?.ReportRollbackFailure(ex.ApplyId, ex.SnapshotId);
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

		private async Task TryShowRestartConfirmationDialogAsync(CancellationToken cancellationToken)
		{
			var notificationService = sessionBridge?.CurrentContext?.NotificationService;
			if (notificationService is null)
			{
				return;
			}

			try
			{
				await notificationService
					.ShowAsync(
						new NotificationOptions
						{
							Title = Strings.Notifications.RestartRequired.Title(),
							Message = Strings.Notifications.RestoreRestartRequired.Message(),
							Severity = NotificationSeverity.Warning,
							Popup = NotificationPopup.Dialog,
							Inbox = true,
							Dismissible = true,
							Target = NotificationTarget.AdminUi,
							Actions =
							[
								new NotificationAction
								{
									Id = "acknowledge-drive-restore-restart-required",
									Label = Strings.Notifications.RestartRequired.Acknowledge(),
									Style = NotificationActionStyle.Primary,
								},
							],
						},
						cancellationToken)
					.ConfigureAwait(false);
			}
			catch (NotificationException ex)
			{
				logger.Warning(
					"Google Drive restore restart dialog could not be displayed ({ErrorCode}); falling back to issue and action status (AD-3).",
					ex.ErrorCode);
			}
			catch (HostInvocationException ex)
			{
				logger.Warning(
					"Google Drive restore restart dialog failed over host transport ({ErrorCode}); falling back to issue and action status (AD-3).",
					ex.Code);
			}
		}
	}
}
