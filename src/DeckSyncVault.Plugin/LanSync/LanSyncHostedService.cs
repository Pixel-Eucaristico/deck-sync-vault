using System.Net.Sockets;
using DeckSyncVault.Plugin.HostStorage;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Serilog;

namespace DeckSyncVault.Plugin.LanSync;

/// <summary>
/// Dedicated <see cref="BackgroundService"/> running the mutual-TLS LAN peer listener independently
/// of Macro Deck's supervisor-owned <c>ASPNETCORE_URLS</c> endpoint (AD-2, E04-REQ-05).
/// </summary>
public sealed class LanSyncHostedService : BackgroundService
{
	private readonly HostPathResolver _pathResolver;
	private readonly LanPeerTlsChannel _channel;
	private readonly LanSyncCoordinator _coordinator;
	private readonly LanPeerDiscoveryService _discoveryService;
	private readonly LanRealtimeSyncWatcher? _realtimeWatcher;
	private readonly LanSecurityPolicyStore? _securityPolicy;
	private readonly LanSyncOptions _options;
	private readonly ILogger _logger;

	public LanSyncHostedService(
		HostPathResolver pathResolver,
		LanPeerTlsChannel channel,
		LanSyncCoordinator coordinator,
		LanPeerDiscoveryService discoveryService,
		IOptions<LanSyncOptions> options,
		ILogger logger,
		LanSecurityPolicyStore? securityPolicy = null,
		LanRealtimeSyncWatcher? realtimeWatcher = null)
	{
		_pathResolver = pathResolver ?? throw new ArgumentNullException(nameof(pathResolver));
		_channel = channel ?? throw new ArgumentNullException(nameof(channel));
		_coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
		_discoveryService = discoveryService ?? throw new ArgumentNullException(nameof(discoveryService));
		_securityPolicy = securityPolicy;
		_realtimeWatcher = realtimeWatcher;
		_options = options?.Value ?? throw new ArgumentNullException(nameof(options));
		_logger = (logger ?? throw new ArgumentNullException(nameof(logger))).ForContext<LanSyncHostedService>();
	}

	protected override async Task ExecuteAsync(CancellationToken stoppingToken)
	{
		if (!_options.AutoStartListener && !_options.EnableDiscovery && !_options.EnableRealtimeAutoSync)
		{
			return;
		}

		if (_pathResolver.TryResolvePluginDataDirectory() is null)
		{
			_logger.Information("Skipping LAN sync listener and discovery startup because plugin storage directory is not configured.");
			return;
		}

		try
		{
			if (_options.AutoStartListener)
			{
				try
				{
					_channel.StartListener(_coordinator.HandleIncomingBatchAsync, stoppingToken);
				}
				catch (SocketException ex)
				{
					_logger.Warning(
						"Dedicated LAN sync TCP listener could not bind port {Port} ({SocketError}); outgoing sync remains available.",
						_options.ListenPort,
						ex.SocketErrorCode);
				}
			}

			if (_options.EnableDiscovery && (_securityPolicy?.DiscoveryEnabled ?? true))
			{
				var advertisedTcpPort = _channel.BoundPort > 0 ? _channel.BoundPort : _options.ListenPort;
				_discoveryService.Start(advertisedTcpPort, stoppingToken);
			}
			else if (_options.EnableDiscovery)
			{
				_logger.Information("Skipping LAN peer UDP auto-discovery because discovery is disabled in local LAN security policy.");
			}

			if (_realtimeWatcher is not null)
			{
				_coordinator.BeginRemoteApplySuppression = _realtimeWatcher.BeginRemoteApplySuppression;
				if (_options.EnableRealtimeAutoSync && (_securityPolicy?.RealtimeAutoSyncEnabled ?? true))
				{
					_realtimeWatcher.Start(stoppingToken);
				}
			}

			await Task.Delay(Timeout.InfiniteTimeSpan, stoppingToken).ConfigureAwait(false);
		}
		catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
		{
		}
		catch (Exception ex) when (ex is SocketException or InvalidOperationException or IOException)
		{
			_logger.Warning("Dedicated LAN sync service stopped gracefully due to {ErrorType}.", ex.GetType().Name);
		}
		finally
		{
			_realtimeWatcher?.Stop();
			await _discoveryService.StopAsync().ConfigureAwait(false);
			await _channel.StopListenerAsync().ConfigureAwait(false);
		}
	}
}
