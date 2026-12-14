using DeckSyncVault.Plugin.LanSync;
using MacroDeck.Localization;
using MacroDeck.Sdk;
using MacroDeck.Sdk.Actions;
using MacroDeck.Sdk.Notifications;
using Serilog;

namespace DeckSyncVault.Plugin.Integration;

/// <summary>
/// Allows the user to explicitly reject/block or unblock discovered LAN machines and toggle
/// automatic UDP 47832 LAN discovery on or off at any time (INV-6).
/// </summary>
public sealed class ManageLanNetworkAccessAction : IDynamicOptionsActionDefinition
{
	public const string ActionId = "manage-lan-network-access";
	public const string OperationParameter = "operation";
	public const string PeerFingerprintParameter = "peerFingerprint";

	public const string OperationBlockPeer = "block-peer";
	public const string OperationUnblockPeer = "unblock-peer";
	public const string OperationDisableDiscovery = "disable-discovery";
	public const string OperationEnableDiscovery = "enable-discovery";
	public const string OperationDisableRealtimeSync = "disable-realtime-sync";
	public const string OperationEnableRealtimeSync = "enable-realtime-sync";

	private readonly LanSecurityPolicyStore _securityPolicy;
	private readonly LanPeerDiscoveryService _discoveryService;
	private readonly LanPeerTlsChannel _tlsChannel;
	private readonly LanRealtimeSyncWatcher _realtimeWatcher;
	private readonly IHostSessionBridge? _sessionBridge;
	private readonly ILogger _logger;

	internal ManageLanNetworkAccessAction(
		LanSecurityPolicyStore securityPolicy,
		LanPeerDiscoveryService discoveryService,
		LanPeerTlsChannel tlsChannel,
		LanRealtimeSyncWatcher realtimeWatcher,
		IHostSessionBridge? sessionBridge,
		ILogger logger)
	{
		_securityPolicy = securityPolicy ?? throw new ArgumentNullException(nameof(securityPolicy));
		_discoveryService = discoveryService ?? throw new ArgumentNullException(nameof(discoveryService));
		_tlsChannel = tlsChannel ?? throw new ArgumentNullException(nameof(tlsChannel));
		_realtimeWatcher = realtimeWatcher ?? throw new ArgumentNullException(nameof(realtimeWatcher));
		_sessionBridge = sessionBridge;
		_logger = (logger ?? throw new ArgumentNullException(nameof(logger))).ForContext<ManageLanNetworkAccessAction>();
	}

	public string Id => ActionId;

	public LocalizedText Name => Strings.Actions.ManageLanAccess.Name();

	public LocalizedText Description => Strings.Actions.ManageLanAccess.Description();

	public ActionRiskCategory RiskCategory => ActionRiskCategory.Network;

	public IReadOnlyList<ActionParameter> Parameters { get; } =
	[
		ActionParameter.Choice(
			OperationParameter,
			[
				new ActionParameterOption { Value = OperationBlockPeer, Label = Strings.Actions.ManageLanAccess.Operations.BlockPeer() },
				new ActionParameterOption { Value = OperationUnblockPeer, Label = Strings.Actions.ManageLanAccess.Operations.UnblockPeer() },
				new ActionParameterOption { Value = OperationDisableDiscovery, Label = Strings.Actions.ManageLanAccess.Operations.DisableDiscovery() },
				new ActionParameterOption { Value = OperationEnableDiscovery, Label = Strings.Actions.ManageLanAccess.Operations.EnableDiscovery() },
				new ActionParameterOption { Value = OperationDisableRealtimeSync, Label = Strings.Actions.ManageLanAccess.Operations.DisableRealtimeSync() },
				new ActionParameterOption { Value = OperationEnableRealtimeSync, Label = Strings.Actions.ManageLanAccess.Operations.EnableRealtimeSync() },
			],
			label: Strings.Actions.ManageLanAccess.Operation.Label(),
			description: Strings.Actions.ManageLanAccess.Operation.Description(),
			defaultValue: OperationBlockPeer,
			required: true),
		ActionParameter.DynamicChoice(
			PeerFingerprintParameter,
			label: Strings.Actions.ManageLanAccess.PeerFingerprint.Label(),
			description: Strings.Actions.ManageLanAccess.PeerFingerprint.Description(),
			placeholder: Strings.Actions.ManageLanAccess.PeerFingerprint.Placeholder(),
			required: false),
	];

	public MacroDeckPlatform Platforms => MacroDeckPlatform.All;

	public Task<DynamicOptionsResult> GetDynamicOptionsAsync(
		DynamicOptionsContext context,
		CancellationToken cancellationToken)
	{
		if (!string.Equals(context.ParameterName, PeerFingerprintParameter, StringComparison.Ordinal))
		{
			return Task.FromResult(new DynamicOptionsResult { Options = [] });
		}

		var operation = context.CurrentParameters.TryGetValue(OperationParameter, out var opVal)
			? opVal?.ToString()?.Trim()
			: OperationBlockPeer;

		if (string.Equals(operation, OperationUnblockPeer, StringComparison.OrdinalIgnoreCase))
		{
			var blocked = _securityPolicy.GetBlockedPeers();
			var options = blocked
				.Select(b => new ActionParameterOption
				{
					Value = b.FingerprintSha256,
					Label = $"{b.PeerId} ({b.FingerprintSha256[..12]}...)",
				})
				.ToList();
			return Task.FromResult(new DynamicOptionsResult { Options = options });
		}

		if (string.Equals(operation, OperationBlockPeer, StringComparison.OrdinalIgnoreCase))
		{
			var discovered = _discoveryService.GetDiscoveredPeers();
			var options = discovered
				.Select(d => new ActionParameterOption
				{
					Value = d.FingerprintSha256,
					Label = $"{d.PeerId} ({d.EndpointDisplay} - {d.Platform})",
				})
				.ToList();
			return Task.FromResult(new DynamicOptionsResult { Options = options });
		}

		return Task.FromResult(new DynamicOptionsResult { Options = [] });
	}

	public IActionExecutor CreateExecutor() =>
		new Executor(_securityPolicy, _discoveryService, _tlsChannel, _realtimeWatcher, _sessionBridge, _logger);

	private sealed class Executor(
		LanSecurityPolicyStore securityPolicy,
		LanPeerDiscoveryService discoveryService,
		LanPeerTlsChannel tlsChannel,
		LanRealtimeSyncWatcher realtimeWatcher,
		IHostSessionBridge? sessionBridge,
		ILogger logger) : IActionExecutor
	{
		public async Task<ActionResult> ExecuteAsync(ActionExecutionContext context)
		{
			var operation = context.Parameters.TryGetValue(OperationParameter, out var opVal)
				? opVal?.ToString()?.Trim()
				: null;

			if (string.Equals(operation, OperationDisableDiscovery, StringComparison.OrdinalIgnoreCase))
			{
				await discoveryService.SetDiscoveryEnabledAsync(false, tlsChannel.BoundPort, context.CancellationToken).ConfigureAwait(false);
				logger.Information("User disabled automatic LAN UDP discovery.");
				if (sessionBridge is not null)
				{
					await sessionBridge.NotifyUserAsync(
						Strings.Notifications.LanAccessTitle(),
						Strings.Notifications.LanDiscoveryDisabled(),
						NotificationSeverity.Info,
						context.CancellationToken).ConfigureAwait(false);
				}

				return ActionResult.Success();
			}

			if (string.Equals(operation, OperationEnableDiscovery, StringComparison.OrdinalIgnoreCase))
			{
				await discoveryService.SetDiscoveryEnabledAsync(true, tlsChannel.BoundPort, context.CancellationToken).ConfigureAwait(false);
				logger.Information("User enabled automatic LAN UDP discovery.");
				if (sessionBridge is not null)
				{
					await sessionBridge.NotifyUserAsync(
						Strings.Notifications.LanAccessTitle(),
						Strings.Notifications.LanDiscoveryEnabled(),
						NotificationSeverity.Success,
						context.CancellationToken).ConfigureAwait(false);
				}

				return ActionResult.Success();
			}

			if (string.Equals(operation, OperationDisableRealtimeSync, StringComparison.OrdinalIgnoreCase))
			{
				securityPolicy.SetRealtimeAutoSyncEnabled(false);
				realtimeWatcher.Stop();
				logger.Information("User paused automatic real-time LAN sync.");
				if (sessionBridge is not null)
				{
					await sessionBridge.NotifyUserAsync(
						Strings.Notifications.LanAccessTitle(),
						Strings.Notifications.RealtimeSyncDisabled(),
						NotificationSeverity.Info,
						context.CancellationToken).ConfigureAwait(false);
				}

				return ActionResult.Success();
			}

			if (string.Equals(operation, OperationEnableRealtimeSync, StringComparison.OrdinalIgnoreCase))
			{
				securityPolicy.SetRealtimeAutoSyncEnabled(true);
				realtimeWatcher.Start();
				realtimeWatcher.ScheduleSync("realtime-enabled");
				logger.Information("User enabled automatic real-time LAN sync.");
				if (sessionBridge is not null)
				{
					await sessionBridge.NotifyUserAsync(
						Strings.Notifications.LanAccessTitle(),
						Strings.Notifications.RealtimeSyncEnabled(),
						NotificationSeverity.Success,
						context.CancellationToken).ConfigureAwait(false);
				}

				return ActionResult.Success();
			}

			var rawFingerprint = context.Parameters.TryGetValue(PeerFingerprintParameter, out var fpVal)
				? fpVal?.ToString()?.Trim()
				: null;

			if (!LanPeerCredentials.TryNormalizeFingerprint(rawFingerprint, out var normalizedFp))
			{
				return ActionResult.Failed(ActionErrorCodes.InvalidParameter, Strings.Setup.LanPeer.Errors.InvalidFingerprint());
			}

			if (string.Equals(operation, OperationBlockPeer, StringComparison.OrdinalIgnoreCase))
			{
				var discovered = discoveryService.GetDiscoveredPeers()
					.FirstOrDefault(p => string.Equals(p.FingerprintSha256, normalizedFp, StringComparison.OrdinalIgnoreCase));
				var blocked = securityPolicy.BlockPeer(normalizedFp, discovered?.PeerId);
				discoveryService.RemoveDiscoveredPeer(normalizedFp);
				logger.Information("Blocked LAN peer {PeerId} ({FingerprintPrefix}...).", blocked.PeerId, blocked.FingerprintSha256[..12]);

				if (sessionBridge is not null)
				{
					await sessionBridge.NotifyUserAsync(
						Strings.Notifications.LanAccessTitle(),
						$"{blocked.PeerId} ({blocked.FingerprintSha256[..12]}...)",
						NotificationSeverity.Warning,
						context.CancellationToken).ConfigureAwait(false);
				}

				return ActionResult.Success();
			}

			if (string.Equals(operation, OperationUnblockPeer, StringComparison.OrdinalIgnoreCase))
			{
				if (!securityPolicy.UnblockPeer(normalizedFp))
				{
					return ActionResult.Failed(ActionErrorCodes.NotFound, Strings.Errors.LanPeerNotBlocked());
				}

				if (discoveryService.IsDiscoveryEnabled)
				{
					await discoveryService.ProbeNowAsync(context.CancellationToken).ConfigureAwait(false);
				}

				logger.Information("Unblocked LAN peer ({FingerprintPrefix}...).", normalizedFp[..12]);
				if (sessionBridge is not null)
				{
					await sessionBridge.NotifyUserAsync(
						Strings.Notifications.LanAccessTitle(),
						Strings.Notifications.LanPeerUnblocked(),
						NotificationSeverity.Success,
						context.CancellationToken).ConfigureAwait(false);
				}

				return ActionResult.Success();
			}

			return ActionResult.Failed(ActionErrorCodes.InvalidParameter, Strings.Errors.LanSyncFailed());
		}
	}
}
