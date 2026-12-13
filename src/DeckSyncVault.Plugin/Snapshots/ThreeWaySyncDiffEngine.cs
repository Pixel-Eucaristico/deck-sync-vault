namespace DeckSyncVault.Plugin.Snapshots;

/// <summary>
/// Persisted common baseline of item SHA-256 hashes from the last converged sync between paired peers.
/// </summary>
public sealed record SyncBaselineState(
	int FormatVersion,
	DateTimeOffset UpdatedAtUtc,
	string? LastOriginPeerId,
	IReadOnlyDictionary<string, string> ItemHashes)
{
	public const int CurrentFormatVersion = 1;

	public static SyncBaselineState Empty { get; } = new(
		CurrentFormatVersion,
		DateTimeOffset.UnixEpoch,
		LastOriginPeerId: null,
		new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
}

/// <summary>
/// Captures both versions of a syncable item modified concurrently on two peers since their common baseline (INV-2).
/// </summary>
public sealed record SyncConflictItem(
	string ConflictId,
	string RelativePathUnderData,
	DateTimeOffset DetectedAtUtc,
	string LocalPeerId,
	string RemotePeerId,
	string? BaselineSha256,
	string? LocalSha256,
	byte[]? LocalContent,
	string? RemoteSha256,
	byte[]? RemoteContent);

/// <summary>
/// Outcome of running a deterministic item-level three-way merge between baseline, local, and remote snapshots.
/// </summary>
public sealed record ThreeWayDiffResult(
	IReadOnlyList<CanonicalSnapshotItem> RemoteWritesToApply,
	IReadOnlyList<string> RemoteDeletesToApply,
	IReadOnlyList<SyncConflictItem> Conflicts,
	IReadOnlyDictionary<string, string> UpdatedBaselineHashes)
{
	public bool HasChangesToApply => RemoteWritesToApply.Count > 0 || RemoteDeletesToApply.Count > 0;

	public bool HasConflicts => Conflicts.Count > 0;
}

/// <summary>
/// Pure, deterministic three-way diff engine ensuring non-conflicting remote changes apply cleanly
/// while concurrent two-sided edits are always preserved as explicit conflicts (E04-REQ-01, INV-2, OKR-2).
/// </summary>
public static class ThreeWaySyncDiffEngine
{
	public static ThreeWayDiffResult ComputeDiff(
		SyncBaselineState baseline,
		CanonicalSnapshot localSnapshot,
		CanonicalSnapshot remoteSnapshot,
		DateTimeOffset detectedAtUtc)
	{
		ArgumentNullException.ThrowIfNull(baseline);
		ArgumentNullException.ThrowIfNull(localSnapshot);
		ArgumentNullException.ThrowIfNull(remoteSnapshot);

		var baselineHashes = baseline.ItemHashes;
		var localLookup = localSnapshot.Items.ToDictionary(
			static i => i.RelativePathUnderData,
			StringComparer.OrdinalIgnoreCase);
		var remoteLookup = remoteSnapshot.Items.ToDictionary(
			static i => i.RelativePathUnderData,
			StringComparer.OrdinalIgnoreCase);

		var allPaths = new SortedSet<string>(StringComparer.Ordinal);
		foreach (var key in baselineHashes.Keys)
		{
			allPaths.Add(key);
		}

		foreach (var item in localSnapshot.Items)
		{
			allPaths.Add(item.RelativePathUnderData);
		}

		foreach (var item in remoteSnapshot.Items)
		{
			allPaths.Add(item.RelativePathUnderData);
		}

		var remoteWrites = new List<CanonicalSnapshotItem>();
		var remoteDeletes = new List<string>();
		var conflicts = new List<SyncConflictItem>();
		var nextBaseline = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

		foreach (var path in allPaths)
		{
			baselineHashes.TryGetValue(path, out var baseHash);
			localLookup.TryGetValue(path, out var localItem);
			remoteLookup.TryGetValue(path, out var remoteItem);

			var localHash = localItem?.Sha256;
			var remoteHash = remoteItem?.Sha256;

			// Case 1: Local and remote already agree (both identical bytes or both absent).
			if (HashesEqual(localHash, remoteHash))
			{
				if (localHash is not null)
				{
					nextBaseline[path] = localHash;
				}

				continue;
			}

			// Case 2: Local matches baseline -> remote-only change (safe to auto-apply).
			if (HashesEqual(localHash, baseHash))
			{
				if (remoteItem is not null)
				{
					remoteWrites.Add(remoteItem);
					nextBaseline[path] = remoteItem.Sha256;
				}
				else if (localItem is not null)
				{
					remoteDeletes.Add(path);
					// Deleted on remote and unchanged locally -> removed from baseline.
				}

				continue;
			}

			// Case 3: Remote matches baseline -> local-only change (preserve local, do not overwrite).
			if (HashesEqual(remoteHash, baseHash))
			{
				if (baseHash is not null)
				{
					// Keep previous baseline until peer also receives our local change.
					nextBaseline[path] = baseHash;
				}

				continue;
			}

			// Case 4: Both peers changed or deleted this item differently since baseline -> explicit conflict (INV-2).
			var conflictId = $"conflict-{detectedAtUtc.ToUniversalTime():yyyyMMddTHHmmssZ}-{Guid.NewGuid().ToString("N")[..8]}";
			conflicts.Add(new SyncConflictItem(
				ConflictId: conflictId,
				RelativePathUnderData: path,
				DetectedAtUtc: detectedAtUtc.ToUniversalTime(),
				LocalPeerId: localSnapshot.Manifest.OriginHostId,
				RemotePeerId: remoteSnapshot.Manifest.OriginHostId,
				BaselineSha256: baseHash,
				LocalSha256: localHash,
				LocalContent: localItem?.Content.ToArray(),
				RemoteSha256: remoteHash,
				RemoteContent: remoteItem?.Content.ToArray()));

			if (baseHash is not null)
			{
				nextBaseline[path] = baseHash;
			}
		}

		return new ThreeWayDiffResult(remoteWrites, remoteDeletes, conflicts, nextBaseline);
	}

	private static bool HashesEqual(string? left, string? right) =>
		string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
}
