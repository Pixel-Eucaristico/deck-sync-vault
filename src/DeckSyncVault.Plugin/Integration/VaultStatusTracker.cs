using System.Globalization;
using DeckSyncVault.Plugin.Backups;
using DeckSyncVault.Plugin.HostStorage;
using DeckSyncVault.Plugin.LanSync;

namespace DeckSyncVault.Plugin.Integration;

/// <summary>
/// Thread-safe, strictly secret-free status snapshot aggregating host readiness, backup targets,
/// LAN peer state, conflict queue depth, loop suppression count, and latest telemetry (E05-REQ-01, INV-4).
/// </summary>
public sealed class VaultStatusTracker
{
	private readonly GitHubBackupCredentials _gitHubCredentials;
	private readonly GoogleDriveBackupCredentials _driveCredentials;
	private readonly LanPeerCredentials _lanPeerCredentials;
	private readonly PreChangeSnapshotStore _snapshotStore;
	private readonly LoopSuppressionTracker _loopTracker;
	private readonly Lock _lock = new();

	private bool _hostReady;
	private int _openConflicts;
	private double _lastSyncLatencyMs;
	private DateTimeOffset? _lastBackupUtc;
	private string _lastOperation = "idle";

	public VaultStatusTracker(
		GitHubBackupCredentials gitHubCredentials,
		GoogleDriveBackupCredentials driveCredentials,
		LanPeerCredentials lanPeerCredentials,
		PreChangeSnapshotStore snapshotStore,
		LoopSuppressionTracker loopTracker)
	{
		_gitHubCredentials = gitHubCredentials ?? throw new ArgumentNullException(nameof(gitHubCredentials));
		_driveCredentials = driveCredentials ?? throw new ArgumentNullException(nameof(driveCredentials));
		_lanPeerCredentials = lanPeerCredentials ?? throw new ArgumentNullException(nameof(lanPeerCredentials));
		_snapshotStore = snapshotStore ?? throw new ArgumentNullException(nameof(snapshotStore));
		_loopTracker = loopTracker ?? throw new ArgumentNullException(nameof(loopTracker));
	}

	public bool HostReady
	{
		get { lock (_lock) { return _hostReady; } }
	}

	public bool GitHubConfigured => _gitHubCredentials.IsConfigured;

	public bool GoogleDriveConfigured => _driveCredentials.IsConfigured;

	public bool LanPeerPaired => _lanPeerCredentials.IsConfigured;

	public int OpenConflictCount
	{
		get { lock (_lock) { return _openConflicts; } }
	}

	public long SuppressedLoopCount => _loopTracker.SuppressedLoopCount;

	public double LastSyncLatencyMs
	{
		get { lock (_lock) { return _lastSyncLatencyMs; } }
	}

	public string LastBackupUtcText
	{
		get
		{
			lock (_lock)
			{
				return _lastBackupUtc.HasValue
					? _lastBackupUtc.Value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)
					: string.Empty;
			}
		}
	}

	public string LastOperation
	{
		get { lock (_lock) { return _lastOperation; } }
	}

	public int LocalSnapshotCount
	{
		get
		{
			try
			{
				return _snapshotStore.ListSnapshotDirectories().Count;
			}
			catch (InvalidOperationException)
			{
				return 0;
			}
		}
	}

	public void SetHostReady(bool ready)
	{
		lock (_lock)
		{
			_hostReady = ready;
		}
	}

	public void SetOpenConflictCount(int count)
	{
		lock (_lock)
		{
			_openConflicts = Math.Max(0, count);
		}
	}

	public void RecordBackupCompleted(string providerId, DateTimeOffset completedUtc)
	{
		lock (_lock)
		{
			_lastBackupUtc = completedUtc.ToUniversalTime();
			_lastOperation = $"backup:{providerId}";
		}
	}

	public void RecordLanSyncCompleted(double durationMs, string ackStatus)
	{
		lock (_lock)
		{
			_lastSyncLatencyMs = Math.Max(0, Math.Round(durationMs, 1));
			_lastOperation = $"lan-sync:{ackStatus}";
		}
	}

	public void RecordOperation(string operationLabel)
	{
		if (string.IsNullOrWhiteSpace(operationLabel))
		{
			return;
		}

		lock (_lock)
		{
			_lastOperation = operationLabel.Trim();
		}
	}
}
