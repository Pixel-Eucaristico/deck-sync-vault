using DeckSyncVault.Plugin.HostStorage;
using MacroDeck.Localization;
using MacroDeck.Plugin.Hosting.Transport;
using MacroDeck.Sdk;
using MacroDeck.Sdk.Actions;
using MacroDeck.Sdk.Notifications;
using Serilog;

namespace DeckSyncVault.Plugin.Integration;

/// <summary>
/// One-click local rollback action restoring Macro Deck's syncable <c>data/</c> directory from the most recent
/// dated pre-change snapshot (or an optional snapshot ID) while keeping local identity untouched (E05-REQ-02, OKR-2, INV-1, INV-3, INV-4).
/// </summary>
public sealed class RollbackLatestSnapshotAction : IActionDefinition
{
	public const string ActionId = "rollback-latest-snapshot";
	public const string SnapshotIdParameter = "snapshotId";

	private readonly HostStateAdapter _hostStateAdapter;
	private readonly PreChangeSnapshotStore _snapshotStore;
	private readonly VaultStatusTracker _statusTracker;
	private readonly IHostSessionBridge? _sessionBridge;
	private readonly ILogger _logger;

	internal RollbackLatestSnapshotAction(
		HostStateAdapter hostStateAdapter,
		PreChangeSnapshotStore snapshotStore,
		VaultStatusTracker statusTracker,
		IHostSessionBridge? sessionBridge,
		ILogger logger)
	{
		_hostStateAdapter = hostStateAdapter ?? throw new ArgumentNullException(nameof(hostStateAdapter));
		_snapshotStore = snapshotStore ?? throw new ArgumentNullException(nameof(snapshotStore));
		_statusTracker = statusTracker ?? throw new ArgumentNullException(nameof(statusTracker));
		_sessionBridge = sessionBridge;
		_logger = (logger ?? throw new ArgumentNullException(nameof(logger))).ForContext<RollbackLatestSnapshotAction>();
	}

	public string Id => ActionId;

	public LocalizedText Name => Strings.Actions.RollbackLatestSnapshot.Name();

	public LocalizedText Description => Strings.Actions.RollbackLatestSnapshot.Description();

	public ActionRiskCategory RiskCategory => ActionRiskCategory.Files;

	public IReadOnlyList<ActionParameter> Parameters { get; } =
	[
		ActionParameter.Text(
			SnapshotIdParameter,
			label: Strings.Actions.RollbackLatestSnapshot.SnapshotId.Label(),
			description: Strings.Actions.RollbackLatestSnapshot.SnapshotId.Description(),
			placeholder: Strings.Actions.RollbackLatestSnapshot.SnapshotId.Placeholder(),
			required: false),
	];

	public MacroDeckPlatform Platforms => MacroDeckPlatform.All;

	public IActionExecutor CreateExecutor() =>
		new Executor(_hostStateAdapter, _snapshotStore, _statusTracker, _sessionBridge, _logger);

	private sealed class Executor(
		HostStateAdapter hostStateAdapter,
		PreChangeSnapshotStore snapshotStore,
		VaultStatusTracker statusTracker,
		IHostSessionBridge? sessionBridge,
		ILogger logger) : IActionExecutor
	{
		public async Task<ActionResult> ExecuteAsync(ActionExecutionContext context)
		{
			var requestedId = context.Parameters.TryGetValue(SnapshotIdParameter, out var rawVal)
				? rawVal?.ToString()?.Trim()
				: null;

			try
			{
				var directories = snapshotStore.ListSnapshotDirectories();
				if (directories.Count == 0)
				{
					return ActionResult.Failed(ActionErrorCodes.NotFound, Strings.Errors.NoLocalSnapshotsAvailable());
				}

				string? targetDirectory;
				if (string.IsNullOrWhiteSpace(requestedId))
				{
					// ListSnapshotDirectories returns newest-first ordering.
					targetDirectory = directories[0];
				}
				else
				{
					targetDirectory = directories.FirstOrDefault(dir =>
						string.Equals(Path.GetFileName(dir), requestedId, StringComparison.OrdinalIgnoreCase));
					if (targetDirectory is null)
					{
						return ActionResult.Failed(ActionErrorCodes.NotFound, Strings.Errors.LocalSnapshotNotFound());
					}
				}

				var result = await hostStateAdapter
					.RollbackFromSnapshotAsync(targetDirectory, context.CancellationToken)
					.ConfigureAwait(false);

				statusTracker.RecordOperation($"rollback:{result.SnapshotId}");
				sessionBridge?.ReportRestartRequired("one-click-rollback", result.SnapshotId);
				await TryShowRestartConfirmationDialogAsync(context.CancellationToken).ConfigureAwait(false);

				logger.Information(
					"One-click rollback restored snapshot {SnapshotId} ({RestoredCount} files restored, {DeletedCount} orphaned removed).",
					result.SnapshotId,
					result.RestoredFileCount,
					result.DeletedOrphanedFileCount);

				return ActionResult.Accepted(Strings.Status.RollbackRestartRequired());
			}
			catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (HostDataNotFoundException)
			{
				return ActionResult.Failed(ActionErrorCodes.NotFound, Strings.Errors.HostDataMissing());
			}
			catch (HostVersionMismatchException)
			{
				return ActionResult.Failed(ActionErrorCodes.Unavailable, Strings.Errors.HostVersionMismatch());
			}
			catch (SnapshotLeakDetectedException)
			{
				return ActionResult.Failed(ActionErrorCodes.ProviderError, Strings.Errors.SnapshotVerificationFailed());
			}
			catch (InvalidOperationException ex) when (ex.Message.Contains(
				HostStorageOptions.PluginDataDirectoryEnvironmentVariable,
				StringComparison.Ordinal))
			{
				return ActionResult.Failed(ActionErrorCodes.NotConfigured, Strings.Errors.PluginStorageUnavailable());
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
							Message = Strings.Notifications.RollbackRestartRequired.Message(),
							Severity = NotificationSeverity.Warning,
							Popup = NotificationPopup.Dialog,
							Inbox = true,
							Dismissible = true,
							Target = NotificationTarget.AdminUi,
							Actions =
							[
								new NotificationAction
								{
									Id = "acknowledge-rollback-restart-required",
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
					"Rollback restart dialog could not be displayed ({ErrorCode}); falling back to issue and action status (AD-3).",
					ex.ErrorCode);
			}
			catch (HostInvocationException ex)
			{
				logger.Warning(
					"Rollback restart dialog failed over host transport ({ErrorCode}); falling back to issue and action status (AD-3).",
					ex.Code);
			}
		}
	}
}
