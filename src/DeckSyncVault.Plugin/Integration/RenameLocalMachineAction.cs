using DeckSyncVault.Plugin.LanSync;
using MacroDeck.Localization;
using MacroDeck.Sdk;
using MacroDeck.Sdk.Actions;
using Serilog;

namespace DeckSyncVault.Plugin.Integration;

/// <summary>
/// Renames this machine's friendly LAN Peer ID (persisted locally without changing its SHA-256 mTLS fingerprint)
/// and immediately broadcasts the new name to nearby LAN peers.
/// </summary>
public sealed class RenameLocalMachineAction : IActionDefinition
{
	public const string ActionId = "rename-local-machine";
	public const string MachineNameParameter = "machineName";

	private readonly PeerIdentityStore _identityStore;
	private readonly LanPeerDiscoveryService _discoveryService;
	private readonly ILogger _logger;

	internal RenameLocalMachineAction(
		PeerIdentityStore identityStore,
		LanPeerDiscoveryService discoveryService,
		ILogger logger)
	{
		_identityStore = identityStore ?? throw new ArgumentNullException(nameof(identityStore));
		_discoveryService = discoveryService ?? throw new ArgumentNullException(nameof(discoveryService));
		_logger = (logger ?? throw new ArgumentNullException(nameof(logger))).ForContext<RenameLocalMachineAction>();
	}

	public string Id => ActionId;

	public LocalizedText Name => Strings.Actions.RenameLocalMachine.Name();

	public LocalizedText Description => Strings.Actions.RenameLocalMachine.Description();

	public ActionRiskCategory RiskCategory => ActionRiskCategory.Files;

	public IReadOnlyList<ActionParameter> Parameters { get; } =
	[
		ActionParameter.Text(
			MachineNameParameter,
			label: Strings.Actions.RenameLocalMachine.MachineName.Label(),
			description: Strings.Actions.RenameLocalMachine.MachineName.Description(),
			placeholder: Strings.Actions.RenameLocalMachine.MachineName.Placeholder(),
			required: true),
	];

	public MacroDeckPlatform Platforms => MacroDeckPlatform.All;

	public IActionExecutor CreateExecutor() => new Executor(_identityStore, _discoveryService, _logger);

	private sealed class Executor(
		PeerIdentityStore identityStore,
		LanPeerDiscoveryService discoveryService,
		ILogger logger) : IActionExecutor
	{
		public async Task<ActionResult> ExecuteAsync(ActionExecutionContext context)
		{
			var rawName = context.Parameters.TryGetValue(MachineNameParameter, out var value)
				? value?.ToString()?.Trim()
				: null;

			if (string.IsNullOrWhiteSpace(rawName) || rawName.Length > 64 || rawName.Any(char.IsControl))
			{
				return ActionResult.Failed(ActionErrorCodes.InvalidParameter, Strings.Setup.LanPeer.Errors.InvalidPeerId());
			}

			try
			{
				var updated = identityStore.SetPeerId(rawName);
				await discoveryService.AnnounceNowAsync(context.CancellationToken).ConfigureAwait(false);
				logger.Information("Renamed local LAN Peer ID to {PeerId} (certificate fingerprint preserved).", updated);
				return ActionResult.Success();
			}
			catch (InvalidOperationException)
			{
				return ActionResult.Failed(ActionErrorCodes.NotConfigured, Strings.Errors.PluginStorageUnavailable());
			}
		}
	}
}
