using System.Text.Json;
using DeckSyncVault.Plugin.HostStorage;

namespace DeckSyncVault.Plugin.LanSync;

/// <summary>
/// Locally persisted record of a LAN machine explicitly rejected/blocked by the user.
/// Stored under <c>lan-identity/</c> and never included in backups or sync batches (INV-4, INV-6).
/// </summary>
public sealed record BlockedLanPeer(
	string FingerprintSha256,
	string PeerId,
	DateTimeOffset BlockedAtUtc);

/// <summary>
/// Manages local-only LAN discovery opt-in/opt-out and explicit per-peer SHA-256 blocklist rules,
/// persisted atomically under <c>MACRO_DECK_PLUGIN_DATA_DIRECTORY/lan-identity/lan-security-policy.json</c>.
/// </summary>
public sealed class LanSecurityPolicyStore
{
	private const string PolicyFileName = "lan-security-policy.json";

	private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
	{
		WriteIndented = true,
	};

	private readonly HostPathResolver? _pathResolver;
	private readonly TimeProvider _timeProvider;
	private readonly Lock _lock = new();
	private bool _loaded;
	private bool _discoveryEnabled = true;
	private bool _realtimeAutoSyncEnabled = true;
	private Dictionary<string, BlockedLanPeer> _blockedPeers = new(StringComparer.OrdinalIgnoreCase);

	public LanSecurityPolicyStore(HostPathResolver pathResolver, TimeProvider timeProvider)
	{
		_pathResolver = pathResolver ?? throw new ArgumentNullException(nameof(pathResolver));
		_timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
	}

	private LanSecurityPolicyStore(TimeProvider timeProvider)
	{
		_timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
		_loaded = true;
	}

	/// <summary>
	/// Creates an isolated in-memory policy store for unit tests.
	/// </summary>
	public static LanSecurityPolicyStore CreateInMemory(TimeProvider? timeProvider = null) =>
		new(timeProvider ?? TimeProvider.System);

	public bool DiscoveryEnabled
	{
		get
		{
			lock (_lock)
			{
				EnsureLoadedNoLock();
				return _discoveryEnabled;
			}
		}
	}

	public bool RealtimeAutoSyncEnabled
	{
		get
		{
			lock (_lock)
			{
				EnsureLoadedNoLock();
				return _realtimeAutoSyncEnabled;
			}
		}
	}

	public void SetRealtimeAutoSyncEnabled(bool enabled)
	{
		lock (_lock)
		{
			EnsureLoadedNoLock();
			if (_realtimeAutoSyncEnabled == enabled)
			{
				return;
			}

			_realtimeAutoSyncEnabled = enabled;
			PersistNoLock();
		}
	}

	public bool IsBlocked(string? fingerprintSha256)
	{
		if (!LanPeerCredentials.TryNormalizeFingerprint(fingerprintSha256, out var normalized))
		{
			return false;
		}

		lock (_lock)
		{
			EnsureLoadedNoLock();
			return _blockedPeers.ContainsKey(normalized);
		}
	}

	public IReadOnlyList<BlockedLanPeer> GetBlockedPeers()
	{
		lock (_lock)
		{
			EnsureLoadedNoLock();
			return _blockedPeers.Values
				.OrderBy(static p => p.PeerId, StringComparer.OrdinalIgnoreCase)
				.ThenBy(static p => p.FingerprintSha256, StringComparer.OrdinalIgnoreCase)
				.ToArray();
		}
	}

	public void SetDiscoveryEnabled(bool enabled)
	{
		lock (_lock)
		{
			EnsureLoadedNoLock();
			if (_discoveryEnabled == enabled)
			{
				return;
			}

			_discoveryEnabled = enabled;
			PersistNoLock();
		}
	}

	public BlockedLanPeer BlockPeer(string fingerprintSha256, string? peerId = null)
	{
		if (!LanPeerCredentials.TryNormalizeFingerprint(fingerprintSha256, out var normalized))
		{
			throw new ArgumentException("A valid 64-character hex SHA-256 fingerprint is required.", nameof(fingerprintSha256));
		}

		var label = string.IsNullOrWhiteSpace(peerId)
			? normalized[..12]
			: peerId.Trim();

		lock (_lock)
		{
			EnsureLoadedNoLock();
			var entry = new BlockedLanPeer(normalized, label, _timeProvider.GetUtcNow().ToUniversalTime());
			_blockedPeers[normalized] = entry;
			PersistNoLock();
			return entry;
		}
	}

	public bool UnblockPeer(string fingerprintSha256)
	{
		if (!LanPeerCredentials.TryNormalizeFingerprint(fingerprintSha256, out var normalized))
		{
			return false;
		}

		lock (_lock)
		{
			EnsureLoadedNoLock();
			if (!_blockedPeers.Remove(normalized))
			{
				return false;
			}

			PersistNoLock();
			return true;
		}
	}

	private void EnsureLoadedNoLock()
	{
		if (_loaded)
		{
			return;
		}

		_loaded = true;

		var policyPath = TryGetPolicyFilePath();
		if (policyPath is null || !File.Exists(policyPath))
		{
			return;
		}

		try
		{
			var json = File.ReadAllText(policyPath);
			var persisted = JsonSerializer.Deserialize<PersistedPolicy>(json, JsonOptions);
			if (persisted is null)
			{
				return;
			}

			_discoveryEnabled = persisted.DiscoveryEnabled;
			_realtimeAutoSyncEnabled = persisted.RealtimeAutoSyncEnabled ?? true;
			_blockedPeers = new Dictionary<string, BlockedLanPeer>(StringComparer.OrdinalIgnoreCase);

			if (persisted.BlockedPeers is not null)
			{
				foreach (var entry in persisted.BlockedPeers)
				{
					if (entry is null || !LanPeerCredentials.TryNormalizeFingerprint(entry.FingerprintSha256, out var normalized))
					{
						continue;
					}

					var peerLabel = string.IsNullOrWhiteSpace(entry.PeerId) ? normalized[..12] : entry.PeerId.Trim();
					_blockedPeers[normalized] = new BlockedLanPeer(normalized, peerLabel, entry.BlockedAtUtc);
				}
			}
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
		{
			// Fail safe to defaults if policy file is unreadable; do not crash plugin startup.
		}
	}

	private void PersistNoLock()
	{
		var policyPath = TryGetPolicyFilePath();
		if (policyPath is null)
		{
			return;
		}

		var dir = Path.GetDirectoryName(policyPath);
		if (!string.IsNullOrEmpty(dir))
		{
			Directory.CreateDirectory(dir);
		}

		var snapshot = new PersistedPolicy(
			DiscoveryEnabled: _discoveryEnabled,
			BlockedPeers: _blockedPeers.Values
				.OrderBy(static p => p.FingerprintSha256, StringComparer.OrdinalIgnoreCase)
				.ToList(),
			RealtimeAutoSyncEnabled: _realtimeAutoSyncEnabled);

		var bytes = JsonSerializer.SerializeToUtf8Bytes(snapshot, JsonOptions);
		var tempPath = $"{policyPath}.{Guid.NewGuid():N}.tmp";
		try
		{
			File.WriteAllBytes(tempPath, bytes);
			File.Move(tempPath, policyPath, overwrite: true);
		}
		finally
		{
			if (File.Exists(tempPath))
			{
				try
				{
					File.Delete(tempPath);
				}
				catch (IOException)
				{
				}
			}
		}
	}

	private string? TryGetPolicyFilePath()
	{
		if (_pathResolver is null)
		{
			return null;
		}

		var pluginDataDir = _pathResolver.TryResolvePluginDataDirectory();
		if (string.IsNullOrWhiteSpace(pluginDataDir))
		{
			return null;
		}

		return Path.Combine(_pathResolver.ResolveLanIdentityDirectory(), PolicyFileName);
	}

	private sealed record PersistedPolicy(
		bool DiscoveryEnabled,
		List<BlockedLanPeer>? BlockedPeers,
		bool? RealtimeAutoSyncEnabled = null);
}
