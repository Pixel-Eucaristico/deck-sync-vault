using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Serilog;

namespace DeckSyncVault.Plugin.LanSync;

/// <summary>
/// Non-secret LAN presence metadata discovered via UDP broadcast/probe for DHCP-friendly endpoint resolution.
/// Discovered endpoints are NEVER trusted on their own: every sync connection still enforces mTLS SHA-256 pinning (INV-6).
/// </summary>
public sealed record DiscoveredLanPeer(
	string PeerId,
	string FingerprintSha256,
	string HostAddress,
	int TcpPort,
	string Platform,
	DateTimeOffset LastSeenUtc)
{
	public string EndpointDisplay => $"{HostAddress}:{TcpPort}";
}

/// <summary>
/// Lightweight pure-.NET UDP LAN auto-discovery service enabling zero-config DHCP IP resolution
/// across Windows, macOS, and Linux peers without leaking any secrets (INV-4, INV-6).
/// </summary>
public sealed class LanPeerDiscoveryService : IDisposable
{
	internal const string ProtocolId = "deck-sync-vault-discovery-v1";
	internal const string KindProbe = "probe";
	internal const string KindAnnounce = "announce";

	private static readonly TimeSpan PeerCacheTtl = TimeSpan.FromMinutes(5);
	private static readonly TimeSpan BeaconInterval = TimeSpan.FromSeconds(30);
	private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

	private readonly PeerIdentityStore _identityStore;
	private readonly LanSyncOptions _options;
	private readonly TimeProvider _timeProvider;
	private readonly ILogger _logger;
	private readonly LanSecurityPolicyStore? _securityPolicy;
	private readonly ConcurrentDictionary<string, DiscoveredLanPeer> _discoveredByFingerprint = new(StringComparer.OrdinalIgnoreCase);
	private readonly ConcurrentDictionary<string, TaskCompletionSource<DiscoveredLanPeer>> _pendingWaiters = new(StringComparer.OrdinalIgnoreCase);
	private readonly Lock _lifecycleLock = new();

	private UdpClient? _udpClient;
	private CancellationTokenSource? _cts;
	private Task? _receiveTask;
	private Task? _beaconTask;
	private int _announcedTcpPort;

	public LanPeerDiscoveryService(
		PeerIdentityStore identityStore,
		IOptions<LanSyncOptions> options,
		TimeProvider timeProvider,
		ILogger logger,
		LanSecurityPolicyStore? securityPolicy = null)
	{
		_identityStore = identityStore ?? throw new ArgumentNullException(nameof(identityStore));
		_options = options?.Value ?? throw new ArgumentNullException(nameof(options));
		_timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
		_logger = (logger ?? throw new ArgumentNullException(nameof(logger))).ForContext<LanPeerDiscoveryService>();
		_securityPolicy = securityPolicy;
	}

	public bool IsDiscoveryEnabled => _securityPolicy?.DiscoveryEnabled ?? true;

	/// <summary>
	/// Actual UDP port currently bound by this discovery listener (or 0 when stopped).
	/// </summary>
	public int BoundDiscoveryPort
	{
		get
		{
			lock (_lifecycleLock)
			{
				return _udpClient?.Client.LocalEndPoint is IPEndPoint ep ? ep.Port : 0;
			}
		}
	}

	/// <summary>
	/// Starts listening for UDP LAN discovery probes and broadcasting periodic non-secret presence beacons.
	/// Degrades gracefully if the UDP port cannot be bound.
	/// </summary>
	public void Start(int tcpListenPort, CancellationToken hostStoppingToken = default)
	{
		lock (_lifecycleLock)
		{
			if (_udpClient is not null)
			{
				return;
			}

			_announcedTcpPort = tcpListenPort > 0 ? tcpListenPort : _options.ListenPort;

			try
			{
				var udp = new UdpClient();
				udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
				udp.Client.Bind(new IPEndPoint(IPAddress.Any, _options.DiscoveryPort));
				udp.EnableBroadcast = true;

				_udpClient = udp;
				_cts = CancellationTokenSource.CreateLinkedTokenSource(hostStoppingToken);
				var boundPort = ((IPEndPoint)udp.Client.LocalEndPoint!).Port;
				_receiveTask = Task.Run(() => ReceiveLoopAsync(udp, _cts.Token), CancellationToken.None);
				_beaconTask = Task.Run(() => BeaconLoopAsync(udp, _cts.Token), CancellationToken.None);

				_logger.Information(
					"Started LAN peer auto-discovery on UDP port {UdpPort} advertising TCP port {TcpPort} (peer={PeerId}).",
					boundPort,
					_announcedTcpPort,
					_identityStore.PeerId);
			}
			catch (Exception ex) when (ex is SocketException or InvalidOperationException or PlatformNotSupportedException)
			{
				_logger.Warning(
					"Could not bind LAN peer discovery UDP port {UdpPort} ({ErrorType}); static/manual endpoints remain available.",
					_options.DiscoveryPort,
					ex.GetType().Name);
			}
		}
	}

	public async Task StopAsync()
	{
		UdpClient? udp;
		CancellationTokenSource? cts;
		Task? receiveTask;
		Task? beaconTask;

		lock (_lifecycleLock)
		{
			udp = _udpClient;
			cts = _cts;
			receiveTask = _receiveTask;
			beaconTask = _beaconTask;
			_udpClient = null;
			_cts = null;
			_receiveTask = null;
			_beaconTask = null;
		}

		if (cts is not null)
		{
			await cts.CancelAsync().ConfigureAwait(false);
		}

		udp?.Dispose();

		foreach (var task in new[] { receiveTask, beaconTask })
		{
			if (task is not null)
			{
				try
				{
					await task.ConfigureAwait(false);
				}
				catch (OperationCanceledException)
				{
				}
			}
		}

		cts?.Dispose();
	}

	public async Task SetDiscoveryEnabledAsync(bool enabled, int tcpListenPort = 0, CancellationToken cancellationToken = default)
	{
		_securityPolicy?.SetDiscoveryEnabled(enabled);

		if (!enabled)
		{
			await StopAsync().ConfigureAwait(false);
			_discoveredByFingerprint.Clear();
			_logger.Information("Disabled LAN peer auto-discovery on UDP port {UdpPort}.", _options.DiscoveryPort);
			return;
		}

		var port = tcpListenPort > 0
			? tcpListenPort
			: (_announcedTcpPort > 0 ? _announcedTcpPort : _options.ListenPort);
		Start(port, CancellationToken.None);
		await ProbeNowAsync(cancellationToken).ConfigureAwait(false);
	}

	public void RemoveDiscoveredPeer(string fingerprintSha256)
	{
		if (LanPeerCredentials.TryNormalizeFingerprint(fingerprintSha256, out var normalized))
		{
			_discoveredByFingerprint.TryRemove(normalized, out _);
		}
	}

	/// <summary>
	/// Returns all active non-expired, non-blocked peers recently discovered on the LAN (excluding this machine).
	/// </summary>
	public IReadOnlyList<DiscoveredLanPeer> GetDiscoveredPeers()
	{
		var cutoff = _timeProvider.GetUtcNow().ToUniversalTime() - PeerCacheTtl;
		var results = new List<DiscoveredLanPeer>();

		foreach (var kvp in _discoveredByFingerprint)
		{
			if (kvp.Value.LastSeenUtc < cutoff)
			{
				_discoveredByFingerprint.TryRemove(kvp.Key, out _);
				continue;
			}

			if (_securityPolicy?.IsBlocked(kvp.Value.FingerprintSha256) == true)
			{
				_discoveredByFingerprint.TryRemove(kvp.Key, out _);
				continue;
			}

			if (!string.Equals(kvp.Value.FingerprintSha256, _identityStore.CertificateSha256Fingerprint, StringComparison.OrdinalIgnoreCase))
			{
				results.Add(kvp.Value);
			}
		}

		results.Sort(static (a, b) => string.Compare(a.PeerId, b.PeerId, StringComparison.OrdinalIgnoreCase));
		return results;
	}

	/// <summary>
	/// Optional callback raised when a previously unseen or newly reconnected LAN peer announces itself.
	/// </summary>
	public event Action<DiscoveredLanPeer>? PeerDiscovered;

	/// <summary>
	/// Registers a discovered peer directly into the live cache (used by incoming beacons and deterministic tests).
	/// </summary>
	public void RegisterDiscoveredPeer(DiscoveredLanPeer peer)
	{
		ArgumentNullException.ThrowIfNull(peer);
		if (!LanPeerCredentials.TryNormalizeFingerprint(peer.FingerprintSha256, out var normalizedFp))
		{
			return;
		}

		if (string.Equals(normalizedFp, _identityStore.CertificateSha256Fingerprint, StringComparison.OrdinalIgnoreCase)
			|| _securityPolicy?.IsBlocked(normalizedFp) == true)
		{
			return;
		}

		var normalized = peer with { FingerprintSha256 = normalizedFp };
		var isNewOrEndpointChanged = !_discoveredByFingerprint.TryGetValue(normalizedFp, out var previous)
			|| !string.Equals(previous.HostAddress, normalized.HostAddress, StringComparison.OrdinalIgnoreCase)
			|| previous.TcpPort != normalized.TcpPort;

		_discoveredByFingerprint[normalizedFp] = normalized;

		if (_pendingWaiters.TryRemove(normalizedFp, out var waiter))
		{
			waiter.TrySetResult(normalized);
		}

		if (isNewOrEndpointChanged)
		{
			try
			{
				PeerDiscovered?.Invoke(normalized);
			}
			catch (Exception ex) when (ex is not OutOfMemoryException)
			{
				_logger.Debug("PeerDiscovered subscriber ignored ({ErrorType}).", ex.GetType().Name);
			}
		}
	}

	/// <summary>
	/// Actively probes the LAN and waits briefly for nearby peers to respond, returning the refreshed list.
	/// Returns immediately when the discovery UDP socket is not bound (for example in isolated unit tests).
	/// </summary>
	public async Task<IReadOnlyList<DiscoveredLanPeer>> DiscoverPeersAsync(
		TimeSpan waitWindow,
		CancellationToken cancellationToken = default)
	{
		if (!IsDiscoveryEnabled)
		{
			return [];
		}

		await ProbeNowAsync(cancellationToken).ConfigureAwait(false);

		if (waitWindow > TimeSpan.Zero && BoundDiscoveryPort > 0)
		{
			try
			{
				await Task.Delay(waitWindow, _timeProvider, cancellationToken).ConfigureAwait(false);
			}
			catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
			{
			}
		}

		return GetDiscoveredPeers();
	}

	/// <summary>
	/// Immediately broadcasts a presence announce packet with this machine's current Peer ID and TCP port.
	/// </summary>
	public async Task AnnounceNowAsync(CancellationToken cancellationToken = default)
	{
		UdpClient? udp;
		lock (_lifecycleLock)
		{
			udp = _udpClient;
		}

		if (udp is null)
		{
			return;
		}

		var announceBytes = SerializePacket(KindAnnounce);
		await BroadcastDatagramAsync(udp, announceBytes, _options.DiscoveryPort, cancellationToken).ConfigureAwait(false);
	}

	/// <summary>
	/// Actively broadcasts a UDP LAN probe so nearby Windows, Mac, and Linux peers announce their current DHCP IPs.
	/// </summary>
	public async Task ProbeNowAsync(CancellationToken cancellationToken = default)
	{
		UdpClient? udp;
		lock (_lifecycleLock)
		{
			udp = _udpClient;
		}

		var probeBytes = SerializePacket(KindProbe);
		if (udp is not null)
		{
			await BroadcastDatagramAsync(udp, probeBytes, _options.DiscoveryPort, cancellationToken).ConfigureAwait(false);
			return;
		}

		if (_options.DiscoveryPort <= 0)
		{
			return;
		}

		try
		{
			using var ephemeral = new UdpClient();
			ephemeral.EnableBroadcast = true;
			await BroadcastDatagramAsync(ephemeral, probeBytes, _options.DiscoveryPort, cancellationToken).ConfigureAwait(false);
		}
		catch (SocketException)
		{
		}
	}

	/// <summary>
	/// Resolves the live DHCP IP and TCP port for a pinned peer by SHA-256 fingerprint.
	/// Checks the fresh cache first; if missing or forced to refresh, sends an active UDP probe and awaits a reply.
	/// </summary>
	public async Task<DiscoveredLanPeer?> ResolvePeerEndpointAsync(
		string pinnedFingerprintSha256,
		bool forceRefresh = false,
		CancellationToken cancellationToken = default)
	{
		if (!LanPeerCredentials.TryNormalizeFingerprint(pinnedFingerprintSha256, out var normalizedFp))
		{
			return null;
		}

		var now = _timeProvider.GetUtcNow().ToUniversalTime();
		if (!forceRefresh
			&& _discoveredByFingerprint.TryGetValue(normalizedFp, out var cached)
			&& (now - cached.LastSeenUtc) <= PeerCacheTtl)
		{
			return cached;
		}

		var waiter = new TaskCompletionSource<DiscoveredLanPeer>(TaskCreationOptions.RunContinuationsAsynchronously);
		_pendingWaiters[normalizedFp] = waiter;

		try
		{
			await ProbeNowAsync(cancellationToken).ConfigureAwait(false);

			using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
			timeoutCts.CancelAfter(_options.DiscoveryProbeTimeout);

			try
			{
				return await waiter.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
			}
			catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
			{
				return _discoveredByFingerprint.TryGetValue(normalizedFp, out var fallback)
					&& (_timeProvider.GetUtcNow().ToUniversalTime() - fallback.LastSeenUtc) <= PeerCacheTtl
					? fallback
					: null;
			}
		}
		finally
		{
			_pendingWaiters.TryRemove(normalizedFp, out _);
		}
	}

	/// <summary>
	/// Parses an incoming discovery UDP datagram, updating the cache for announces and returning an announce payload for probes.
	/// </summary>
	internal byte[]? HandleDiscoveryDatagram(ReadOnlySpan<byte> payload, IPAddress senderAddress)
	{
		DiscoveryPacket? packet;
		try
		{
			packet = JsonSerializer.Deserialize<DiscoveryPacket>(payload, JsonOptions);
		}
		catch (JsonException)
		{
			return null;
		}

		if (packet is null || !string.Equals(packet.Protocol, ProtocolId, StringComparison.Ordinal))
		{
			return null;
		}

		if (LanPeerCredentials.TryNormalizeFingerprint(packet.FingerprintSha256, out var normalizedFp)
			&& _securityPolicy?.IsBlocked(normalizedFp) == true)
		{
			return null;
		}

		if (LanPeerCredentials.TryNormalizeFingerprint(packet.FingerprintSha256, out normalizedFp)
			&& !string.Equals(normalizedFp, _identityStore.CertificateSha256Fingerprint, StringComparison.OrdinalIgnoreCase)
			&& !string.IsNullOrWhiteSpace(packet.PeerId)
			&& packet.TcpPort is >= 1 and <= 65535)
		{
			var hostIp = senderAddress.IsIPv4MappedToIPv6
				? senderAddress.MapToIPv4().ToString()
				: senderAddress.ToString();

			RegisterDiscoveredPeer(new DiscoveredLanPeer(
				PeerId: packet.PeerId.Trim(),
				FingerprintSha256: normalizedFp,
				HostAddress: hostIp,
				TcpPort: packet.TcpPort,
				Platform: string.IsNullOrWhiteSpace(packet.Platform) ? "unknown" : packet.Platform.Trim(),
				LastSeenUtc: _timeProvider.GetUtcNow().ToUniversalTime()));
		}

		if (string.Equals(packet.Kind, KindProbe, StringComparison.Ordinal))
		{
			return SerializePacket(KindAnnounce);
		}

		return null;
	}

	internal byte[] SerializePacket(string kind)
	{
		var packet = new DiscoveryPacket(
			Protocol: ProtocolId,
			Kind: kind,
			PeerId: _identityStore.PeerId,
			FingerprintSha256: _identityStore.CertificateSha256Fingerprint,
			TcpPort: _announcedTcpPort > 0 ? _announcedTcpPort : _options.ListenPort,
			Platform: ResolvePlatformTag());

		return JsonSerializer.SerializeToUtf8Bytes(packet, JsonOptions);
	}

	private async Task ReceiveLoopAsync(UdpClient udp, CancellationToken cancellationToken)
	{
		while (!cancellationToken.IsCancellationRequested)
		{
			UdpReceiveResult received;
			try
			{
				received = await udp.ReceiveAsync(cancellationToken).ConfigureAwait(false);
			}
			catch (OperationCanceledException)
			{
				break;
			}
			catch (ObjectDisposedException)
			{
				break;
			}
			catch (SocketException) when (cancellationToken.IsCancellationRequested)
			{
				break;
			}
			catch (SocketException)
			{
				continue;
			}

			var replyBytes = HandleDiscoveryDatagram(received.Buffer, received.RemoteEndPoint.Address);
			if (replyBytes is not null)
			{
				try
				{
					await udp.SendAsync(replyBytes, received.RemoteEndPoint, cancellationToken).ConfigureAwait(false);
				}
				catch (Exception ex) when (ex is SocketException or ObjectDisposedException or OperationCanceledException)
				{
				}
			}
		}
	}

	private async Task BeaconLoopAsync(UdpClient udp, CancellationToken cancellationToken)
	{
		// Announce presence and discover peers immediately on startup.
		await BroadcastDatagramAsync(udp, SerializePacket(KindAnnounce), _options.DiscoveryPort, cancellationToken).ConfigureAwait(false);
		await BroadcastDatagramAsync(udp, SerializePacket(KindProbe), _options.DiscoveryPort, cancellationToken).ConfigureAwait(false);

		using var timer = new PeriodicTimer(BeaconInterval);
		try
		{
			while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
			{
				await BroadcastDatagramAsync(udp, SerializePacket(KindAnnounce), _options.DiscoveryPort, cancellationToken).ConfigureAwait(false);
			}
		}
		catch (OperationCanceledException)
		{
		}
	}

	private static async Task BroadcastDatagramAsync(
		UdpClient udp,
		byte[] datagram,
		int port,
		CancellationToken cancellationToken)
	{
		if (port is < 1 or > 65535)
		{
			return;
		}

		var targets = CollectBroadcastAddresses();
		foreach (var address in targets)
		{
			try
			{
				await udp.SendAsync(datagram, new IPEndPoint(address, port), cancellationToken).ConfigureAwait(false);
			}
			catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
			{
			}
		}
	}

	private static List<IPAddress> CollectBroadcastAddresses()
	{
		var seen = new HashSet<IPAddress> { IPAddress.Broadcast };
		var result = new List<IPAddress> { IPAddress.Broadcast };

		try
		{
			foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
			{
				if (nic.OperationalStatus != OperationalStatus.Up
					|| nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
				{
					continue;
				}

				foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
				{
					if (unicast.Address.AddressFamily != AddressFamily.InterNetwork || unicast.IPv4Mask is null)
					{
						continue;
					}

					var ipBytes = unicast.Address.GetAddressBytes();
					var maskBytes = unicast.IPv4Mask.GetAddressBytes();
					if (ipBytes.Length != 4 || maskBytes.Length != 4)
					{
						continue;
					}

					var broadcastBytes = new byte[4];
					for (var i = 0; i < 4; i++)
					{
						broadcastBytes[i] = (byte)(ipBytes[i] | ~maskBytes[i]);
					}

					var broadcastAddress = new IPAddress(broadcastBytes);
					if (seen.Add(broadcastAddress))
					{
						result.Add(broadcastAddress);
					}
				}
			}
		}
		catch (NetworkInformationException)
		{
		}

		return result;
	}

	private static string ResolvePlatformTag()
	{
		if (OperatingSystem.IsWindows())
		{
			return "win-x64";
		}

		if (OperatingSystem.IsMacOS())
		{
			return "osx-arm64";
		}

		if (OperatingSystem.IsLinux())
		{
			return "linux-x64";
		}

		return RuntimeInformation.RuntimeIdentifier;
	}

	public void Dispose()
	{
		_cts?.Cancel();
		_udpClient?.Dispose();
		_cts?.Dispose();
		_udpClient = null;
		_cts = null;
		_receiveTask = null;
		_beaconTask = null;
	}

	private sealed record DiscoveryPacket(
		string Protocol,
		string Kind,
		string PeerId,
		string FingerprintSha256,
		int TcpPort,
		string Platform);
}
