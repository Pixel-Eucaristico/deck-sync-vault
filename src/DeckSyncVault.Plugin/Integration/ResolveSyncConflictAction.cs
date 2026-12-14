using DeckSyncVault.Plugin.HostStorage;
using DeckSyncVault.Plugin.LanSync;
using MacroDeck.Localization;
using MacroDeck.Sdk;
using MacroDeck.Sdk.Actions;
using MacroDeck.Sdk.Notifications;
using Serilog;

namespace DeckSyncVault.Plugin.Integration;

/// <summary>
/// Resolves one quarantined two-sided or declined destructive sync conflict (or all pending conflicts
/// in one batch), keeping the local version or applying the remote peer's version live via
/// <c>macrodeck-mcp/1</c> with pre-change rollback protection (E04-REQ-07, INV-2, OKR-2).
/// </summary>
public sealed class ResolveSyncConflictAction : IDynamicOptionsActionDefinition
{
	public const string ActionId = "resolve-sync-conflict";
	public const string ConflictIdParameter = "conflictId";
	public const string ResolutionParameter = "resolution";
	public const string AllConflictsValue = "__all__";
	public const string ChoiceKeepLocal = "keep-local";
	public const string ChoiceTakeRemote = "take-remote";

	private readonly LanSyncCoordinator _coordinator;
	private readonly SyncConflictStore _conflictStore;
	private readonly IHostSessionBridge? _sessionBridge;
	private readonly ILogger _logger;

	internal ResolveSyncConflictAction(
		LanSyncCoordinator coordinator,
		SyncConflictStore conflictStore,
		IHostSessionBridge? sessionBridge,
		ILogger logger)
	{
		_coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
		_conflictStore = conflictStore ?? throw new ArgumentNullException(nameof(conflictStore));
		_sessionBridge = sessionBridge;
		_logger = (logger ?? throw new ArgumentNullException(nameof(logger))).ForContext<ResolveSyncConflictAction>();
	}

	public string Id => ActionId;

	public LocalizedText Name => Strings.Actions.ResolveSyncConflict.Name();

	public LocalizedText Description => Strings.Actions.ResolveSyncConflict.Description();

	public ActionRiskCategory RiskCategory => ActionRiskCategory.None;

	public IReadOnlyList<ActionParameter> Parameters { get; } =
	[
		ActionParameter.DynamicChoice(
			ConflictIdParameter,
			label: Strings.Actions.ResolveSyncConflict.ConflictId.Label(),
			description: Strings.Actions.ResolveSyncConflict.ConflictId.Description(),
			placeholder: Strings.Actions.ResolveSyncConflict.AllConflictsOption(),
			required: true),
		ActionParameter.Choice(
			ResolutionParameter,
			[
				new ActionParameterOption { Value = ChoiceKeepLocal, Label = Strings.Actions.ResolveSyncConflict.ChoiceKeepLocal() },
				new ActionParameterOption { Value = ChoiceTakeRemote, Label = Strings.Actions.ResolveSyncConflict.ChoiceTakeRemote() },
			],
			label: Strings.Actions.ResolveSyncConflict.Resolution.Label(),
			defaultValue: ChoiceKeepLocal,
			required: true),
	];

	public MacroDeckPlatform Platforms => MacroDeckPlatform.All;

	public async Task<DynamicOptionsResult> GetDynamicOptionsAsync(
		DynamicOptionsContext context,
		CancellationToken cancellationToken)
	{
		if (!string.Equals(context.ParameterName, ConflictIdParameter, StringComparison.Ordinal))
		{
			return new DynamicOptionsResult { Options = [] };
		}

		var openConflicts = await _conflictStore.ListOpenConflictsAsync(cancellationToken).ConfigureAwait(false);
		var options = new List<ActionParameterOption>(openConflicts.Count + 1);

		if (openConflicts.Count > 0)
		{
			options.Add(new ActionParameterOption
			{
				Value = AllConflictsValue,
				Label = Strings.Actions.ResolveSyncConflict.AllConflictsOption(),
			});

			foreach (var conflict in openConflicts)
			{
				options.Add(new ActionParameterOption
				{
					Value = conflict.ConflictId,
					Label = $"{conflict.RelativePathUnderData} ({conflict.RemotePeerId})",
				});
			}
		}

		return new DynamicOptionsResult { Options = options };
	}

	public IActionExecutor CreateExecutor() => new Executor(_coordinator, _sessionBridge, _logger);

	private sealed class Executor(
		LanSyncCoordinator coordinator,
		IHostSessionBridge? sessionBridge,
		ILogger logger) : IActionExecutor
	{
		public async Task<ActionResult> ExecuteAsync(ActionExecutionContext context)
		{
			var conflictId = context.Parameters.TryGetValue(ConflictIdParameter, out var idVal)
				? idVal?.ToString()?.Trim()
				: null;
			if (string.IsNullOrWhiteSpace(conflictId))
			{
				return ActionResult.Failed(ActionErrorCodes.InvalidParameter, Strings.Errors.ConflictNotFound());
			}

			var choiceRaw = context.Parameters.TryGetValue(ResolutionParameter, out var choiceVal)
				? choiceVal?.ToString()?.Trim()
				: ChoiceKeepLocal;

			var choice = string.Equals(choiceRaw, ChoiceTakeRemote, StringComparison.OrdinalIgnoreCase)
				? ConflictResolutionChoice.TakeRemote
				: ConflictResolutionChoice.KeepLocal;

			try
			{
				if (string.Equals(conflictId, AllConflictsValue, StringComparison.OrdinalIgnoreCase))
				{
					var batch = await coordinator.ResolveAllConflictsAsync(choice, context.CancellationToken)
						.ConfigureAwait(false);

					if (batch.ResolvedCount == 0)
					{
						return ActionResult.Failed(ActionErrorCodes.NotFound, Strings.Errors.ConflictNotFound());
					}

					if (sessionBridge is not null)
					{
						await sessionBridge.NotifyUserAsync(
							Strings.Notifications.LanSyncTitle(),
							$"Resolved {batch.ResolvedCount} conflict(s) ({choiceRaw}).",
							NotificationSeverity.Success,
							context.CancellationToken).ConfigureAwait(false);
					}

					return ActionResult.Success();
				}

				_ = await coordinator.ResolveConflictAsync(conflictId, choice, context.CancellationToken)
					.ConfigureAwait(false);

				return ActionResult.Success();
			}
			catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (KeyNotFoundException)
			{
				return ActionResult.Failed(ActionErrorCodes.NotFound, Strings.Errors.ConflictNotFound());
			}
			catch (HostApiNotConfiguredException)
			{
				return ActionResult.Failed(ActionErrorCodes.NotConfigured, Strings.Errors.LocalApiNotConfigured());
			}
			catch (HostApiUnavailableException)
			{
				return ActionResult.Failed(ActionErrorCodes.Unavailable, Strings.Errors.LocalApiUnavailable());
			}
			catch (DeckApplyFailedException ex)
			{
				logger.Error("Conflict resolution apply {ApplyId} failed (rolledBack={RolledBack}).", ex.ApplyId, ex.RollbackSucceeded);
				return ex.RollbackSucceeded
					? ActionResult.Failed(ActionErrorCodes.ProviderError, Strings.Errors.ApplyRolledBack())
					: ActionResult.Failed(ActionErrorCodes.ProviderError, Strings.Errors.ApplyRollbackFailed());
			}
		}
	}
}
