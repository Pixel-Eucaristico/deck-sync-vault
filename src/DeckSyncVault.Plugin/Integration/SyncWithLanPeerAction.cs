using System.Globalization;
using DeckSyncVault.Plugin.HostStorage;
using DeckSyncVault.Plugin.LanSync;
using MacroDeck.Localization;
using MacroDeck.Sdk;
using MacroDeck.Sdk.Actions;
using MacroDeck.Sdk.Notifications;
using Serilog;

namespace DeckSyncVault.Plugin.Integration;

/// <summary>
/// Performs 1-click bidirectional LAN sync with paired Windows/Mac/Linux peers over mutual TLS
/// with explicit dynamic peer selection, origin-tagged loop suppression, live MCP zero-restart apply
/// when configured, and visual toast summary notifications (E04-REQ-06..08, INV-6, CM-1).
/// </summary>
public sealed class SyncWithLanPeerAction : IDynamicOptionsActionDefinition
{
	public const string ActionId = "sync-lan-peer";
	public const string PeerIdParameter = "peerId";
	public const string AllPairedPeersValue = "__all__";

	private readonly LanSyncCoordinator _coordinator;
	private readonly LanPeerCredentials _peerCredentials;
	private readonly IHostSessionBridge? _sessionBridge;
	private readonly VaultStatusTracker? _statusTracker;
	private readonly ILogger _logger;

	internal SyncWithLanPeerAction(
		LanSyncCoordinator coordinator,
		LanPeerCredentials peerCredentials,
		IHostSessionBridge? sessionBridge,
		VaultStatusTracker? statusTracker,
		ILogger logger)
	{
		_coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
		_peerCredentials = peerCredentials ?? throw new ArgumentNullException(nameof(peerCredentials));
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
		ActionParameter.DynamicChoice(
			PeerIdParameter,
			label: Strings.Actions.SyncLanPeer.PeerId.Label(),
			description: Strings.Actions.SyncLanPeer.PeerId.Description(),
			placeholder: Strings.Actions.SyncLanPeer.PeerId.Placeholder(),
			required: false),
	];

	public MacroDeckPlatform Platforms => MacroDeckPlatform.All;

	public Task<DynamicOptionsResult> GetDynamicOptionsAsync(
		DynamicOptionsContext context,
		CancellationToken cancellationToken)
	{
		if (!string.Equals(context.ParameterName, PeerIdParameter, StringComparison.Ordinal))
		{
			return Task.FromResult(new DynamicOptionsResult { Options = [] });
		}

		var peers = _peerCredentials.Peers;
		var options = new List<ActionParameterOption>(peers.Count + 1);
		foreach (var peer in peers)
		{
			options.Add(new ActionParameterOption
			{
				Value = peer.PeerId,
				Label = $"{peer.PeerId} ({peer.EndpointDisplay})",
			});
		}

		if (peers.Count > 0)
		{
			options.Add(new ActionParameterOption
			{
				Value = AllPairedPeersValue,
				Label = Strings.Actions.SyncLanPeer.AllPairedPeersOption(),
			});
		}

		return Task.FromResult(new DynamicOptionsResult { Options = options });
	}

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
				if (string.IsNullOrWhiteSpace(targetPeerId)
					|| string.Equals(targetPeerId, AllPairedPeersValue, StringComparison.OrdinalIgnoreCase))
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

				if (sessionBridge is not null)
				{
					var peersLabel = outcome.PeerOutcomes is { Count: > 0 }
						? string.Join(", ", outcome.PeerOutcomes.Select(static p => p.PeerId))
						: (targetPeerId ?? "LAN");
					var msText = Math.Round(outcome.DurationMs).ToString("0", CultureInfo.InvariantCulture);
					LocalizedText summary = $"{peersLabel}: sent {outcome.AppliedCount}, pulled {outcome.PulledCount} | pending={outcome.ConflictCount} | {msText} ms (live)";

					var severity = outcome.ConflictCount > 0
						? NotificationSeverity.Warning
						: NotificationSeverity.Success;

					await sessionBridge.NotifyUserAsync(
						Strings.Notifications.LanSyncTitle(),
						summary,
						severity,
						context.CancellationToken).ConfigureAwait(false);
				}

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
			catch (LanPeerTransportException ex)
			{
				logger.Warning("Direct LAN sync failed with code {ErrorCode}.", ex.ErrorCode);
				var localizedError = ex.ErrorCode switch
				{
					"not-configured" => Strings.Errors.LanPeerNotConfigured(),
					"peer-blocked" => Strings.Setup.LanPeer.Errors.PeerIsBlocked(),
					"peer-auth-failed" => Strings.Errors.LanPeerAuthFailed(),
					"unreachable" or "timeout" => Strings.Errors.LanPeerUnreachable(),
					_ => Strings.Errors.LanSyncFailed(),
				};

				if (sessionBridge is not null)
				{
					await sessionBridge.NotifyUserAsync(
						Strings.Notifications.LanSyncTitle(),
						localizedError,
						NotificationSeverity.Error,
						context.CancellationToken).ConfigureAwait(false);
				}

				return ex.ErrorCode switch
				{
					"not-configured" => ActionResult.Failed(ActionErrorCodes.NotConfigured, localizedError),
					"unreachable" or "timeout" => ActionResult.Failed(ActionErrorCodes.Unavailable, localizedError),
					_ => ActionResult.Failed(ActionErrorCodes.ProviderError, localizedError),
				};
			}
		}
	}
}
