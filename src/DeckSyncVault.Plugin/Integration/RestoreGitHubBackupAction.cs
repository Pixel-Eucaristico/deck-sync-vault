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
/// atomically restores a chosen encrypted GitHub snapshot (INV-3, INV-4, INV-5, INV-7),
/// records OKR-3 timing telemetry, and requests owner restart confirmation (AD-3).
/// </summary>
public sealed class RestoreGitHubBackupAction : IActionDefinition
{
	public const string ActionId = "restore-github-backup";
	public const string SnapshotIdParameter = "snapshotId";
	public const string RecoveryKeyParameter = "recoveryKey";

	private readonly BackupRestoreCoordinator _restoreCoordinator;
	private readonly IHostSessionBridge? _sessionBridge;
	private readonly ILogger _logger;

	public RestoreGitHubBackupAction(BackupRestoreCoordinator restoreCoordinator, ILogger logger)
		: this(restoreCoordinator, sessionBridge: null, logger)
	{
	}

	internal RestoreGitHubBackupAction(
		BackupRestoreCoordinator restoreCoordinator,
		IHostSessionBridge? sessionBridge,
		ILogger logger)
	{
		_restoreCoordinator = restoreCoordinator ?? throw new ArgumentNullException(nameof(restoreCoordinator));
		_sessionBridge = sessionBridge;
		_logger = (logger ?? throw new ArgumentNullException(nameof(logger))).ForContext<RestoreGitHubBackupAction>();
	}

	public string Id => ActionId;

	public LocalizedText Name => Strings.Actions.RestoreGitHubBackup.Name();

	public LocalizedText Description => Strings.Actions.RestoreGitHubBackup.Description();

	public ActionRiskCategory RiskCategory => ActionRiskCategory.Files;

	public IReadOnlyList<ActionParameter> Parameters { get; } =
	[
		ActionParameter.Text(
			SnapshotIdParameter,
			label: Strings.Actions.RestoreGitHubBackup.SnapshotId.Label(),
			description: Strings.Actions.RestoreGitHubBackup.SnapshotId.Description(),
			placeholder: Strings.Actions.RestoreGitHubBackup.SnapshotId.Placeholder(),
			required: false),
		ActionParameter.Secret(
			RecoveryKeyParameter,
			label: Strings.Actions.RestoreGitHubBackup.RecoveryKey.Label(),
			description: Strings.Actions.RestoreGitHubBackup.RecoveryKey.Description(),
			required: false),
	];

	public MacroDeckPlatform Platforms => MacroDeckPlatform.All;

	public IActionExecutor CreateExecutor() => new Executor(_restoreCoordinator, _sessionBridge, _logger);

	private sealed class Executor(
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
					.RestoreSnapshotAsync(snapshotId, recoveryKeyOverride, context.CancellationToken)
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
				logger.Warning("GitHub restore aborted because host data was missing: {Message}", ex.Message);
				return ActionResult.Failed(ActionErrorCodes.NotFound, Strings.Errors.HostDataMissing());
			}
			catch (HostVersionMismatchException ex)
			{
				logger.Error("GitHub restore aborted due to host version mismatch: {Message}", ex.Message);
				return ActionResult.Failed(ActionErrorCodes.Unavailable, Strings.Errors.HostVersionMismatch());
			}
			catch (SnapshotDecryptionException)
			{
				logger.Warning("GitHub restore failed authenticated decryption (wrong recovery key or tampered envelope).");
				return ActionResult.Failed(ActionErrorCodes.ProviderError, Strings.Errors.RestoreDecryptionFailed());
			}
			catch (SnapshotFormatException ex)
			{
				logger.Error("GitHub restore failed integrity or format validation: {Message}", ex.Message);
				return ActionResult.Failed(ActionErrorCodes.ProviderError, Strings.Errors.RestoreIntegrityFailed());
			}
			catch (SnapshotLeakDetectedException ex)
			{
				logger.Error("GitHub restore rejected due to INV-4 exclusion verification: {Message}", ex.Message);
				return ActionResult.Failed(ActionErrorCodes.ProviderError, Strings.Errors.SnapshotVerificationFailed());
			}
			catch (DeckApplyFailedException ex)
			{
				if (ex.RollbackSucceeded)
				{
					logger.Error(
						"GitHub restore apply {ApplyId} was interrupted and rolled back cleanly to snapshot {SnapshotId}.",
						ex.ApplyId,
						ex.SnapshotId);
					return ActionResult.Failed(ActionErrorCodes.ProviderError, Strings.Errors.ApplyRolledBack());
				}

				logger.Error(
					"GitHub restore apply {ApplyId} failed and rollback from snapshot {SnapshotId} also failed.",
					ex.ApplyId,
					ex.SnapshotId);
				sessionBridge?.ReportRollbackFailure(ex.ApplyId, ex.SnapshotId);
				return ActionResult.Failed(ActionErrorCodes.ProviderError, Strings.Errors.ApplyRollbackFailed());
			}
			catch (BackupStoreException ex)
			{
				logger.Warning("GitHub restore failed with provider code {ErrorCode}.", ex.ErrorCode);
				return ex.ErrorCode switch
				{
					"not-configured" => ActionResult.Failed(ActionErrorCodes.NotConfigured, Strings.Errors.GitHubNotConfigured()),
					"snapshot-not-found" => ActionResult.Failed(ActionErrorCodes.NotFound, Strings.Errors.GitHubSnapshotNotFound()),
					"repository-public" => ActionResult.Failed(ActionErrorCodes.ProviderError, Strings.Setup.GitHub.Errors.RepositoryMustBePrivate()),
					"unauthorized" or "forbidden" => ActionResult.Failed(ActionErrorCodes.ProviderError, Strings.Setup.GitHub.Errors.TokenRejected()),
					"repository-not-found" => ActionResult.Failed(ActionErrorCodes.NotFound, Strings.Setup.GitHub.Errors.RepositoryNotFound()),
					"rate-limited" => ActionResult.Failed(ActionErrorCodes.Unavailable, Strings.Setup.GitHub.Errors.RateLimited()),
					_ => ActionResult.Failed(ActionErrorCodes.ProviderError, Strings.Errors.GitHubRestoreFailed()),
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
									Id = "acknowledge-restore-restart-required",
									Label = Strings.Notifications.RestartRequired.Acknowledge(),
									Style = NotificationActionStyle.Primary,
								},
							],
						},
						cancellationToken)
					.ConfigureAwait(false);
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (NotificationException ex)
			{
				logger.Warning(
					"Restore restart confirmation dialog could not be displayed ({ErrorCode}); falling back to integration issue and action status (AD-3).",
					ex.ErrorCode);
			}
			catch (HostInvocationException ex)
			{
				logger.Warning(
					"Restore restart confirmation dialog failed over host transport ({ErrorCode}); falling back to integration issue and action status (AD-3).",
					ex.Code);
			}
		}
	}
}
