using DeckSyncVault.Plugin.HostStorage;
using DeckSyncVault.Plugin.LanSync;
using MacroDeck.Localization;
using MacroDeck.Sdk;
using MacroDeck.Sdk.Actions;
using Serilog;

namespace DeckSyncVault.Plugin.Integration;

/// <summary>
/// Pushes local deck changes to the paired LAN peer over mutual TLS with origin-tagged loop suppression
/// and OKR-1 latency telemetry (E04-REQ-06..08, INV-6, CM-1).
/// </summary>
public sealed class SyncWithLanPeerAction : IActionDefinition
{
	public const string ActionId = "sync-lan-peer";
	public const string PeerIdParameter = "peerId";

	private readonly LanSyncCoordinator _coordinator;
	private readonly IHostSessionBridge? _sessionBridge;
	private readonly VaultStatusTracker? _statusTracker;
	private readonly ILogger _logger;

	internal SyncWithLanPeerAction(
		LanSyncCoordinator coordinator,
		IHostSessionBridge? sessionBridge,
		VaultStatusTracker? statusTracker,
		ILogger logger)
	{
		_coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
		_sessionBridge = sessionBridge;
		_statusTracker = statusTracker;
		_logger = (logger ?? throw new ArgumentNullException(nameof(logger))).ForContext<SyncWithLanPeerAction>();
	}

	public string Id => ActionId;

	public LocalizedText Name => Strings.Actions.SyncLanPeer.Name();

	public LocalizedText Description => Strings.Actions.SyncLanPeer.Description();

	public ActionRiskCategory RiskCategory => ActionRiskCategory.Network;

	public IReadOnlyList<ActionParameter> Parameters { get; } =
	[
		ActionParameter.Text(
			PeerIdParameter,
			label: Strings.Actions.SyncLanPeer.PeerId.Label(),
			description: Strings.Actions.SyncLanPeer.PeerId.Description(),
			placeholder: Strings.Actions.SyncLanPeer.PeerId.Placeholder(),
			required: false),
	];

	public MacroDeckPlatform Platforms => MacroDeckPlatform.All;

	public IActionExecutor CreateExecutor() => new Executor(_coordinator, _sessionBridge, _statusTracker, _logger);

	private sealed class Executor(
		LanSyncCoordinator coordinator,
		IHostSessionBridge? sessionBridge,
		VaultStatusTracker? statusTracker,
		ILogger logger) : IActionExecutor
	{
		public async Task<ActionResult> ExecuteAsync(ActionExecutionContext context)
		{
			try
			{
				var targetPeerId = context.Parameters.TryGetValue(PeerIdParameter, out var rawPeer)
					? rawPeer?.ToString()?.Trim()
					: null;
				if (string.IsNullOrWhiteSpace(targetPeerId))
				{
					targetPeerId = null;
				}

				var outcome = await coordinator.PushSyncToAllPeersAsync(
						targetPeerId: targetPeerId,
						cancellationToken: context.CancellationToken)
					.ConfigureAwait(false);
				statusTracker?.RecordLanSyncCompleted(outcome.DurationMs, outcome.AckStatus);

				if (!outcome.AuditWrite.Persisted)
				{
					sessionBridge?.ReportAuditLogFailure();
					return ActionResult.Failed(ActionErrorCodes.ProviderError, Strings.Errors.AuditWriteFailed());
				}

				sessionBridge?.ClearAuditLogFailure();

				if (outcome.ConflictCount > 0)
				{
					return ActionResult.Accepted(Strings.Status.LanSyncConflictsPreserved());
				}

				return ActionResult.Success();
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
			catch (LanPeerTransportException ex)
			{
				logger.Warning("Direct LAN sync failed with code {ErrorCode}.", ex.ErrorCode);
				return ex.ErrorCode switch
				{
					"not-configured" => ActionResult.Failed(ActionErrorCodes.NotConfigured, Strings.Errors.LanPeerNotConfigured()),
					"peer-auth-failed" => ActionResult.Failed(ActionErrorCodes.ProviderError, Strings.Errors.LanPeerAuthFailed()),
					"unreachable" or "timeout" => ActionResult.Failed(ActionErrorCodes.Unavailable, Strings.Errors.LanPeerUnreachable()),
					_ => ActionResult.Failed(ActionErrorCodes.ProviderError, Strings.Errors.LanSyncFailed()),
				};
			}
		}
	}
}
