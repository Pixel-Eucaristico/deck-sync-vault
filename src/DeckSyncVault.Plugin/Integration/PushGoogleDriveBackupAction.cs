using DeckSyncVault.Plugin.Backups;
using DeckSyncVault.Plugin.HostStorage;
using MacroDeck.Localization;
using MacroDeck.Sdk;
using MacroDeck.Sdk.Actions;
using Serilog;

namespace DeckSyncVault.Plugin.Integration;

/// <summary>
/// Captures a schema-validated canonical snapshot, encrypts it with the owner recovery key (INV-7),
/// uploads it to Google Drive via REST API v3, and records UTC audit telemetry (E03-REQ-02, E03-REQ-03).
/// </summary>
public sealed class PushGoogleDriveBackupAction : IActionDefinition
{
	public const string ActionId = "push-google-drive-backup";
	private const string ReasonParameter = "reason";

	private readonly GoogleDriveBackupCoordinator _coordinator;
	private readonly IHostSessionBridge? _sessionBridge;
	private readonly VaultStatusTracker? _statusTracker;
	private readonly ILogger _logger;

	public PushGoogleDriveBackupAction(GoogleDriveBackupCoordinator coordinator, ILogger logger)
		: this(coordinator, sessionBridge: null, statusTracker: null, logger)
	{
	}

	internal PushGoogleDriveBackupAction(
		GoogleDriveBackupCoordinator coordinator,
		IHostSessionBridge? sessionBridge,
		VaultStatusTracker? statusTracker,
		ILogger logger)
	{
		_coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
		_sessionBridge = sessionBridge;
		_statusTracker = statusTracker;
		_logger = (logger ?? throw new ArgumentNullException(nameof(logger))).ForContext<PushGoogleDriveBackupAction>();
	}

	public string Id => ActionId;

	public LocalizedText Name => Strings.Actions.PushGoogleDriveBackup.Name();

	public LocalizedText Description => Strings.Actions.PushGoogleDriveBackup.Description();

	public ActionRiskCategory RiskCategory => ActionRiskCategory.Network;

	public IReadOnlyList<ActionParameter> Parameters { get; } =
	[
		ActionParameter.Text(
			ReasonParameter,
			label: Strings.Actions.PushGitHubBackup.Reason.Label(),
			description: Strings.Actions.PushGitHubBackup.Reason.Description(),
			placeholder: Strings.Actions.PushGitHubBackup.Reason.Placeholder(),
			required: false),
	];

	public MacroDeckPlatform Platforms => MacroDeckPlatform.All;

	public IActionExecutor CreateExecutor() => new Executor(_coordinator, _sessionBridge, _statusTracker, _logger);

	private sealed class Executor(
		GoogleDriveBackupCoordinator coordinator,
		IHostSessionBridge? sessionBridge,
		VaultStatusTracker? statusTracker,
		ILogger logger) : IActionExecutor
	{
		public async Task<ActionResult> ExecuteAsync(ActionExecutionContext context)
		{
			var reason = context.Parameters.TryGetValue(ReasonParameter, out var value)
				? value?.ToString()
				: null;

			try
			{
				var outcome = await coordinator.PushBackupAsync(reason, context.CancellationToken).ConfigureAwait(false);
				statusTracker?.RecordBackupCompleted(GoogleDriveBackupStoreProvider.GoogleDriveProviderId, outcome.CompletedUtc);

				if (!outcome.AuditWrite.Persisted)
				{
					sessionBridge?.ReportAuditLogFailure();
					return ActionResult.Failed(ActionErrorCodes.ProviderError, Strings.Errors.AuditWriteFailed());
				}

				sessionBridge?.ClearAuditLogFailure();
				return ActionResult.Success();
			}
			catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (HostApiNotConfiguredException ex)
			{
				logger.Warning("Google Drive backup push aborted because local Macro Deck API is not configured: {Message}", ex.Message);
				return ActionResult.Failed(ActionErrorCodes.NotConfigured, Strings.Errors.LocalApiNotConfigured());
			}
			catch (HostApiUnavailableException ex)
			{
				logger.Warning("Google Drive backup push aborted because local Macro Deck API is unavailable: {Message}", ex.Message);
				return ActionResult.Failed(ActionErrorCodes.Unavailable, Strings.Errors.LocalApiUnavailable());
			}
			catch (HostVersionMismatchException ex)
			{
				logger.Error("Google Drive backup push aborted due to host version mismatch: {Message}", ex.Message);
				return ActionResult.Failed(ActionErrorCodes.Unavailable, Strings.Errors.HostVersionMismatch());
			}
			catch (SnapshotLeakDetectedException ex)
			{
				logger.Error("Google Drive backup push rejected due to INV-4 secret verification failure: {Message}", ex.Message);
				return ActionResult.Failed(ActionErrorCodes.ProviderError, Strings.Errors.SnapshotVerificationFailed());
			}
			catch (BackupStoreException ex)
			{
				logger.Warning("Google Drive backup push failed with code {ErrorCode}.", ex.ErrorCode);
				return ex.ErrorCode switch
				{
					"not-configured" => ActionResult.Failed(ActionErrorCodes.NotConfigured, Strings.Errors.GoogleDriveNotConfigured()),
					"reauth-required" or "forbidden" => ActionResult.Failed(ActionErrorCodes.ProviderError, Strings.Errors.GoogleDriveReauthRequired()),
					"rate-limited" => ActionResult.Failed(ActionErrorCodes.Unavailable, Strings.Errors.GoogleDriveRateLimited()),
					_ => ActionResult.Failed(ActionErrorCodes.ProviderError, Strings.Errors.GoogleDrivePushFailed()),
				};
			}
		}
	}
}
