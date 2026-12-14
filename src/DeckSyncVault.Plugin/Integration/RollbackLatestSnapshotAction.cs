using DeckSyncVault.Plugin.HostStorage;
using MacroDeck.Localization;
using MacroDeck.Sdk;
using MacroDeck.Sdk.Actions;
using MacroDeck.Sdk.Notifications;
using Serilog;

namespace DeckSyncVault.Plugin.Integration;

/// <summary>
/// One-click live rollback action that first tries Macro Deck's official <c>macrodeck-mcp/1</c> <c>undo</c>
/// tool (when a recent live batch exists) or restores the newest (or specified) verified pre-change snapshot
/// live via <c>macrodeck-mcp/1</c> with zero disk writes and zero restart (E05-REQ-02, OKR-2, INV-1, INV-3, INV-4).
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

	public ActionRiskCategory RiskCategory => ActionRiskCategory.None;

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
				string? targetDirectory = null;
				if (!string.IsNullOrWhiteSpace(requestedId))
				{
					var directories = snapshotStore.ListSnapshotDirectories();
					targetDirectory = directories.FirstOrDefault(dir =>
						string.Equals(Path.GetFileName(dir), requestedId, StringComparison.OrdinalIgnoreCase));
					if (targetDirectory is null)
					{
						return ActionResult.Failed(ActionErrorCodes.NotFound, Strings.Errors.LocalSnapshotNotFound());
					}
				}

				var result = await hostStateAdapter
					.RollbackLatestOrSnapshotAsync(targetDirectory, context.CancellationToken)
					.ConfigureAwait(false);

				statusTracker.RecordOperation($"rollback:{result.SnapshotId}");

				if (sessionBridge is not null)
				{
					await sessionBridge.NotifyUserAsync(
						Strings.Actions.RollbackLatestSnapshot.Name(),
						Strings.Notifications.RollbackCompleted(),
						NotificationSeverity.Success,
						context.CancellationToken).ConfigureAwait(false);
				}

				logger.Information(
					"One-click live rollback completed for {SnapshotId} (officialUndo={UsedUndo}, restored={RestoredCount}, staleDeleted={DeletedCount}).",
					result.SnapshotId,
					result.UsedOfficialUndo,
					result.RestoredItemCount,
					result.DeletedOrphanedItemCount);

				return ActionResult.Success();
			}
			catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (FileNotFoundException)
			{
				return ActionResult.Failed(ActionErrorCodes.NotFound, Strings.Errors.NoLocalSnapshotsAvailable());
			}
			catch (HostApiNotConfiguredException)
			{
				return ActionResult.Failed(ActionErrorCodes.NotConfigured, Strings.Errors.LocalApiNotConfigured());
			}
			catch (HostApiUnavailableException)
			{
				return ActionResult.Failed(ActionErrorCodes.Unavailable, Strings.Errors.LocalApiUnavailable());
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
	}
}
