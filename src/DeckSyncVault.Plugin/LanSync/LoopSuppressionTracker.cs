namespace DeckSyncVault.Plugin.LanSync;

/// <summary>
/// Origin-tagged loop suppression tracker preventing ping-pong re-sync cycles between paired peers (AD-7, CM-1).
/// </summary>
public sealed class LoopSuppressionTracker
{
	private readonly TimeProvider _timeProvider;
	private readonly TimeSpan _suppressionWindow;
	private readonly Lock _lock = new();
	private readonly List<AppliedBatchRecord> _recentApplied = [];
	private long _suppressedLoopCount;

	public LoopSuppressionTracker(TimeProvider timeProvider, TimeSpan? suppressionWindow = null)
	{
		_timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
		_suppressionWindow = suppressionWindow ?? TimeSpan.FromMinutes(2);
	}

	public long SuppressedLoopCount
	{
		get
		{
			lock (_lock)
			{
				return _suppressedLoopCount;
			}
		}
	}

	/// <summary>
	/// Records the resulting local manifest hash produced by applying a remote batch from <paramref name="originPeerId"/>.
	/// </summary>
	public void RecordAppliedRemoteBatch(string originPeerId, string resultingManifestSha256)
	{
		if (string.IsNullOrWhiteSpace(originPeerId) || string.IsNullOrWhiteSpace(resultingManifestSha256))
		{
			return;
		}

		var now = _timeProvider.GetUtcNow().ToUniversalTime();
		lock (_lock)
		{
			PruneExpiredUnlocked(now);
			_recentApplied.Add(new AppliedBatchRecord(originPeerId.Trim(), resultingManifestSha256.Trim(), now));
			if (_recentApplied.Count > 64)
			{
				_recentApplied.RemoveRange(0, _recentApplied.Count - 64);
			}
		}
	}

	/// <summary>
	/// Returns <see langword="true"/> if an outgoing local push carrying <paramref name="currentManifestSha256"/>
	/// is merely an echo of a recently applied remote batch (incrementing <see cref="SuppressedLoopCount"/>).
	/// </summary>
	public bool ShouldSuppressOutgoingEcho(string currentManifestSha256)
	{
		if (string.IsNullOrWhiteSpace(currentManifestSha256))
		{
			return false;
		}

		var now = _timeProvider.GetUtcNow().ToUniversalTime();
		lock (_lock)
		{
			PruneExpiredUnlocked(now);
			var matched = _recentApplied.Any(r =>
				string.Equals(r.ManifestSha256, currentManifestSha256, StringComparison.OrdinalIgnoreCase));

			if (matched)
			{
				_suppressedLoopCount++;
			}

			return matched;
		}
	}

	/// <summary>
	/// Returns <see langword="true"/> if an incoming batch carries our own peer ID or matches an already-applied manifest hash.
	/// </summary>
	public bool ShouldSuppressIncomingBatch(string localPeerId, string incomingOriginPeerId, string? incomingManifestSha256)
	{
		if (string.Equals(localPeerId, incomingOriginPeerId, StringComparison.OrdinalIgnoreCase))
		{
			lock (_lock)
			{
				_suppressedLoopCount++;
			}

			return true;
		}

		if (string.IsNullOrWhiteSpace(incomingManifestSha256))
		{
			return false;
		}

		var now = _timeProvider.GetUtcNow().ToUniversalTime();
		lock (_lock)
		{
			PruneExpiredUnlocked(now);
			var matched = _recentApplied.Any(r =>
				string.Equals(r.ManifestSha256, incomingManifestSha256, StringComparison.OrdinalIgnoreCase));

			if (matched)
			{
				_suppressedLoopCount++;
			}

			return matched;
		}
	}

	private void PruneExpiredUnlocked(DateTimeOffset now)
	{
		var cutoff = now - _suppressionWindow;
		_recentApplied.RemoveAll(r => r.AppliedAtUtc < cutoff);
	}

	private sealed record AppliedBatchRecord(
		string OriginPeerId,
		string ManifestSha256,
		DateTimeOffset AppliedAtUtc);
}
