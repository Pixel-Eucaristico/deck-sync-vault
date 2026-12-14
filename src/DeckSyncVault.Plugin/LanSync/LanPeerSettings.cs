using System.Globalization;
using System.Net;

namespace DeckSyncVault.Plugin.LanSync;

/// <summary>
/// Configurable transport bounds for the dedicated mutual-TLS LAN sync channel (AD-2, AD-4).
/// </summary>
public sealed class LanSyncOptions
{
	public const int DefaultListenPort = 47831;
	public const int DefaultDiscoveryPort = 47832;

	public IPAddress ListenAddress { get; set; } = IPAddress.Any;

	public int ListenPort { get; set; } = DefaultListenPort;

	/// <summary>
	/// UDP port used for zero-config LAN peer discovery over DHCP networks.
	/// </summary>
	public int DiscoveryPort { get; set; } = DefaultDiscoveryPort;

	/// <summary>
	/// When false, the background listener does not bind a TCP port automatically (useful for unit tests).
	/// </summary>
	public bool AutoStartListener { get; set; }

	/// <summary>
	/// When true, broadcasts and answers non-secret UDP discovery probes for DHCP IP resolution.
	/// </summary>
	public bool EnableDiscovery { get; set; }

	/// <summary>
	/// When true, automatically listens to Macro Deck's <c>WidgetsChanged</c> events and lightweight
	/// <c>macrodeck-mcp/1</c> state fingerprints to push changes in real time (debounced, loop-suppressed)
	/// to paired LAN peers without requiring manual button clicks.
	/// </summary>
	public bool EnableRealtimeAutoSync { get; set; }

	public TimeSpan RealtimeDebounceDelay { get; set; } = TimeSpan.FromMilliseconds(1500);

	public TimeSpan RealtimePollInterval { get; set; } = TimeSpan.FromSeconds(5);

	public TimeSpan DiscoveryProbeTimeout { get; set; } = TimeSpan.FromMilliseconds(1500);

	public TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(10);

	public TimeSpan IoTimeout { get; set; } = TimeSpan.FromSeconds(30);

	public int MaxMessageBytes { get; set; } = 64 * 1024 * 1024;
}

/// <summary>
/// Immutable snapshot of a paired LAN counterpart peer authenticated via certificate pinning (INV-6, AD-6).
/// </summary>
public sealed record LanPeerConfigSnapshot(
	Guid EntryId,
	string PeerId,
	string PeerHost,
	int PeerPort,
	string PinnedCertificateSha256,
	string OriginHostId)
{
	public bool IsAutoDiscovery =>
		string.Equals(PeerHost, LanPeerCredentials.AutoEndpointHost, StringComparison.OrdinalIgnoreCase);

	public string EndpointDisplay => IsAutoDiscovery
		? LanPeerCredentials.AutoEndpointHost
		: $"{PeerHost}:{PeerPort}";
}

/// <summary>
/// Thread-safe in-memory holder for one or more paired LAN peer configurations and validation helpers.
/// </summary>
public sealed class LanPeerCredentials
{
	private readonly Lock _lock = new();
	private List<LanPeerConfigSnapshot> _peers = [];

	/// <summary>
	/// Snapshot of all currently paired LAN peers (Windows, macOS, and Linux).
	/// </summary>
	public IReadOnlyList<LanPeerConfigSnapshot> Peers
	{
		get
		{
			lock (_lock)
			{
				return _peers.Count == 0 ? [] : _peers.ToArray();
			}
		}
	}

	/// <summary>
	/// First configured peer, retained for single-peer callers.
	/// </summary>
	public LanPeerConfigSnapshot? Current
	{
		get
		{
			lock (_lock)
			{
				return _peers.Count > 0 ? _peers[0] : null;
			}
		}
	}

	public int Count
	{
		get
		{
			lock (_lock)
			{
				return _peers.Count;
			}
		}
	}

	public bool IsConfigured => Count > 0;

	public LanPeerConfigSnapshot? FindByEntryId(Guid entryId)
	{
		lock (_lock)
		{
			return _peers.FirstOrDefault(p => p.EntryId == entryId);
		}
	}

	public LanPeerConfigSnapshot? FindByPeerId(string? peerId)
	{
		if (string.IsNullOrWhiteSpace(peerId))
		{
			return null;
		}

		var trimmed = peerId.Trim();
		lock (_lock)
		{
			return _peers.FirstOrDefault(p => string.Equals(p.PeerId, trimmed, StringComparison.OrdinalIgnoreCase));
		}
	}

	/// <summary>
	/// Replaces the peer list with a single peer snapshot (legacy single-peer helper).
	/// </summary>
	public void Update(LanPeerConfigSnapshot snapshot)
	{
		ArgumentNullException.ThrowIfNull(snapshot);
		lock (_lock)
		{
			_peers = [snapshot];
		}
	}

	/// <summary>
	/// Adds a new paired peer or updates an existing peer matching <see cref="LanPeerConfigSnapshot.EntryId"/>
	/// or <see cref="LanPeerConfigSnapshot.PeerId"/>.
	/// </summary>
	public void AddOrUpdate(LanPeerConfigSnapshot snapshot)
	{
		ArgumentNullException.ThrowIfNull(snapshot);
		lock (_lock)
		{
			var existingIdx = _peers.FindIndex(p =>
				p.EntryId == snapshot.EntryId
				|| string.Equals(p.PeerId, snapshot.PeerId, StringComparison.OrdinalIgnoreCase));

			if (existingIdx >= 0)
			{
				_peers[existingIdx] = snapshot;
			}
			else
			{
				_peers.Add(snapshot);
			}
		}
	}

	/// <summary>
	/// Atomically replaces all loaded LAN peer configurations.
	/// </summary>
	public void ReplaceAll(IEnumerable<LanPeerConfigSnapshot> peers)
	{
		ArgumentNullException.ThrowIfNull(peers);
		var list = peers.Where(static p => p is not null).ToList();
		lock (_lock)
		{
			_peers = list;
		}
	}

	public void Clear()
	{
		lock (_lock)
		{
			_peers = [];
		}
	}

	public const string AutoEndpointHost = "auto";

	/// <summary>
	/// Parses a LAN endpoint in <c>host:port</c> form, <c>host</c> (defaulting to port 47831),
	/// or blank/<c>auto</c> for automatic DHCP LAN discovery.
	/// </summary>
	public static bool TryParseEndpoint(string? raw, out string host, out int port)
	{
		host = string.Empty;
		port = 0;

		if (string.IsNullOrWhiteSpace(raw)
			|| string.Equals(raw.Trim(), AutoEndpointHost, StringComparison.OrdinalIgnoreCase))
		{
			host = AutoEndpointHost;
			port = LanSyncOptions.DefaultListenPort;
			return true;
		}

		var trimmed = raw.Trim();
		if (trimmed.Contains("://", StringComparison.Ordinal) || trimmed.Contains('/') || trimmed.Contains('@'))
		{
			return false;
		}

		// Bracketed IPv6: [::1]:47831
		if (trimmed.StartsWith('['))
		{
			var closeIdx = trimmed.IndexOf(']');
			if (closeIdx <= 1)
			{
				return false;
			}

			var ipv6 = trimmed[1..closeIdx];
			if (!IPAddress.TryParse(ipv6, out _))
			{
				return false;
			}

			var rest = trimmed[(closeIdx + 1)..];
			if (rest.Length == 0)
			{
				host = ipv6;
				port = LanSyncOptions.DefaultListenPort;
				return true;
			}

			if (!rest.StartsWith(':') || !int.TryParse(rest[1..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedPort)
				|| parsedPort is < 1 or > 65535)
			{
				return false;
			}

			host = ipv6;
			port = parsedPort;
			return true;
		}

		var colonIdx = trimmed.LastIndexOf(':');
		if (colonIdx < 0)
		{
			if (trimmed.Any(char.IsWhiteSpace))
			{
				return false;
			}

			host = trimmed;
			port = LanSyncOptions.DefaultListenPort;
			return true;
		}

		var candidateHost = trimmed[..colonIdx].Trim();
		var portStr = trimmed[(colonIdx + 1)..].Trim();
		if (string.IsNullOrWhiteSpace(candidateHost)
			|| candidateHost.Any(char.IsWhiteSpace)
			|| !int.TryParse(portStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var p)
			|| p is < 1 or > 65535)
		{
			return false;
		}

		host = candidateHost;
		port = p;
		return true;
	}

	/// <summary>
	/// Validates and normalizes a 64-character SHA-256 certificate fingerprint (accepting optional colons or spaces).
	/// </summary>
	public static bool TryNormalizeFingerprint(string? raw, out string normalizedHex)
	{
		normalizedHex = string.Empty;
		if (string.IsNullOrWhiteSpace(raw))
		{
			return false;
		}

		var stripped = new string(raw.Where(static c => c is not (':' or ' ' or '-' or '\t')).ToArray()).ToUpperInvariant();
		if (stripped.Length != 64 || !stripped.All(Uri.IsHexDigit))
		{
			return false;
		}

		normalizedHex = stripped;
		return true;
	}
}
