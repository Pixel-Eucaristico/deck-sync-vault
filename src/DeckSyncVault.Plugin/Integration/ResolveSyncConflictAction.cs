using DeckSyncVault.Plugin.HostStorage;
using DeckSyncVault.Plugin.LanSync;
using MacroDeck.Localization;
using MacroDeck.Sdk;
using MacroDeck.Sdk.Actions;
using Serilog;

namespace DeckSyncVault.Plugin.Integration;

/// <summary>
/// Resolves a quarantined two-sided sync conflict by keeping the local version or atomically
/// applying the remote peer's version with pre-change rollback protection (E04-REQ-07, INV-2, OKR-2).
/// </summary>
public sealed class ResolveSyncConflictAction : IActionDefinition
{
	public const string ActionId = "resolve-sync-conflict";
	public const string ConflictIdParameter = "conflictId";
	public const string ResolutionParameter = "resolution";
	public const string ChoiceKeepLocal = "keep-local";
	public const string ChoiceTakeRemote = "take-remote";

	private readonly LanSyncCoordinator _coordinator;
	private readonly IHostSessionBridge? _sessionBridge;
	private readonly ILogger _logger;

	internal ResolveSyncConflictAction(
		LanSyncCoordinator coordinator,
		IHostSessionBridge? sessionBridge,
		ILogger logger)
	{
		_coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
		_sessionBridge = sessionBridge;
		_logger = (logger ?? throw new ArgumentNullException(nameof(logger))).ForContext<ResolveSyncConflictAction>();
	}

	public string Id => ActionId;

	public LocalizedText Name => Strings.Actions.ResolveSyncConflict.Name();

	public LocalizedText Description => Strings.Actions.ResolveSyncConflict.Description();

	public ActionRiskCategory RiskCategory => ActionRiskCategory.Files;

	public IReadOnlyList<ActionParameter> Parameters { get; } =
	[
		ActionParameter.Text(
			ConflictIdParameter,
			label: Strings.Actions.ResolveSyncConflict.ConflictId.Label(),
			description: Strings.Actions.ResolveSyncConflict.ConflictId.Description(),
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
				var outcome = await coordinator.ResolveConflictAsync(conflictId, choice, context.CancellationToken)
					.ConfigureAwait(false);

				if (outcome.ApplyResult is not null)
				{
					sessionBridge?.ReportRestartRequired(outcome.ApplyResult.ApplyId, outcome.ApplyResult.SnapshotId);
					return ActionResult.Accepted(Strings.Status.RestartRequired());
				}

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
			catch (DeckApplyFailedException ex)
			{
				logger.Error("Conflict resolution apply {ApplyId} failed (rolledBack={RolledBack}).", ex.ApplyId, ex.RollbackSucceeded);
				if (!ex.RollbackSucceeded)
				{
					sessionBridge?.ReportRollbackFailure(ex.ApplyId, ex.SnapshotId);
					return ActionResult.Failed(ActionErrorCodes.ProviderError, Strings.Errors.ApplyRollbackFailed());
				}

				return ActionResult.Failed(ActionErrorCodes.ProviderError, Strings.Errors.ApplyRolledBack());
			}
		}
	}
}
