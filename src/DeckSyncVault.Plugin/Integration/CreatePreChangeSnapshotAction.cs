using DeckSyncVault.Plugin.HostStorage;
using MacroDeck.Localization;
using MacroDeck.Sdk;
using MacroDeck.Sdk.Actions;
using Serilog;

namespace DeckSyncVault.Plugin.Integration;

/// <summary>
/// Validates the local Macro Deck 3 host schema and creates a dated, secret-free pre-change snapshot.
/// </summary>
public sealed class CreatePreChangeSnapshotAction : IActionDefinition
{
	private const string ReasonParameter = "reason";

	private readonly HostStateAdapter _hostStateAdapter;
	private readonly IHostSessionBridge? _sessionBridge;
	private readonly ILogger _logger;

	public CreatePreChangeSnapshotAction(HostStateAdapter hostStateAdapter, ILogger logger)
		: this(hostStateAdapter, sessionBridge: null, logger)
	{
	}

	internal CreatePreChangeSnapshotAction(
		HostStateAdapter hostStateAdapter,
		IHostSessionBridge? sessionBridge,
		ILogger logger)
	{
		_hostStateAdapter = hostStateAdapter;
		_sessionBridge = sessionBridge;
		_logger = logger.ForContext<CreatePreChangeSnapshotAction>();
	}

	public string Id => "create-pre-change-snapshot";

	public LocalizedText Name => Strings.Actions.CreateSnapshot.Name();

	public LocalizedText Description => Strings.Actions.CreateSnapshot.Description();

	public ActionRiskCategory RiskCategory => ActionRiskCategory.Files;

	public IReadOnlyList<ActionParameter> Parameters { get; } =
	[
		ActionParameter.Text(
			ReasonParameter,
			label: Strings.Actions.CreateSnapshot.Reason.Label(),
			description: Strings.Actions.CreateSnapshot.Reason.Description(),
			placeholder: Strings.Actions.CreateSnapshot.Reason.Placeholder(),
			required: false),
	];

	public MacroDeckPlatform Platforms => MacroDeckPlatform.All;

	public IActionExecutor CreateExecutor() => new Executor(_hostStateAdapter, _sessionBridge, _logger);

	private sealed class Executor : IActionExecutor
	{
		private readonly HostStateAdapter _hostStateAdapter;
		private readonly IHostSessionBridge? _sessionBridge;
		private readonly ILogger _logger;

		public Executor(
			HostStateAdapter hostStateAdapter,
			IHostSessionBridge? sessionBridge,
			ILogger logger)
		{
			_hostStateAdapter = hostStateAdapter;
			_sessionBridge = sessionBridge;
			_logger = logger;
		}

		public async Task<ActionResult> ExecuteAsync(ActionExecutionContext context)
		{
			var reason = context.Parameters.TryGetValue(ReasonParameter, out var value)
				? value?.ToString()
				: null;

			try
			{
				var (snapshot, auditWrite) = await _hostStateAdapter
					.CreatePreChangeSnapshotWithAuditAsync(reason, context.CancellationToken)
					.ConfigureAwait(false);

				if (!auditWrite.Persisted)
				{
					_sessionBridge?.ReportAuditLogFailure();
					return ActionResult.Failed(ActionErrorCodes.ProviderError, Strings.Errors.AuditWriteFailed());
				}

				_sessionBridge?.ClearAuditLogFailure();

				_logger.Information(
					"Snapshot action completed for {SnapshotId} ({FileCount} files).",
					snapshot.SnapshotId,
					snapshot.FileCount);

				return ActionResult.Success();
			}
			catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (HostApiNotConfiguredException ex)
			{
				_logger.Warning("Pre-change snapshot aborted because local Macro Deck API is not configured: {Message}", ex.Message);
				return ActionResult.Failed(ActionErrorCodes.NotConfigured, Strings.Errors.LocalApiNotConfigured());
			}
			catch (HostApiUnavailableException ex)
			{
				_logger.Warning("Pre-change snapshot aborted because local Macro Deck API is unavailable: {Message}", ex.Message);
				return ActionResult.Failed(ActionErrorCodes.Unavailable, Strings.Errors.LocalApiUnavailable());
			}
			catch (HostVersionMismatchException ex)
			{
				_logger.Error("Pre-change snapshot aborted due to host version mismatch: {Message}", ex.Message);
				return ActionResult.Failed(ActionErrorCodes.Unavailable, Strings.Errors.HostVersionMismatch());
			}
			catch (SnapshotLeakDetectedException ex)
			{
				_logger.Error("Pre-change snapshot failed post-write verification: {Message}", ex.Message);
				return ActionResult.Failed(ActionErrorCodes.ProviderError, Strings.Errors.SnapshotVerificationFailed());
			}
			catch (InvalidOperationException ex) when (ex.Message.Contains(
				HostStorageOptions.PluginDataDirectoryEnvironmentVariable,
				StringComparison.Ordinal))
			{
				_logger.Warning("Pre-change snapshot could not resolve plugin storage: {Message}", ex.Message);
				return ActionResult.Failed(ActionErrorCodes.NotConfigured, Strings.Errors.PluginStorageUnavailable());
			}
		}
	}
}
