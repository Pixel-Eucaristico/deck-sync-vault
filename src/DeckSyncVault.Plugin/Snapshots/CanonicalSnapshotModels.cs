using System.Security.Cryptography;
using System.Text;

namespace DeckSyncVault.Plugin.Snapshots;

/// <summary>
/// Metadata entry describing a single syncable file inside a <see cref="CanonicalSnapshot"/>.
/// </summary>
public sealed record CanonicalSnapshotItemEntry(
	string RelativePathUnderData,
	long SizeBytes,
	string Sha256);

/// <summary>
/// Canonical manifest describing a versioned, deterministic snapshot of syncable Macro Deck state (AD-1).
/// </summary>
public sealed record CanonicalSnapshotManifest(
	int FormatVersion,
	string SnapshotId,
	DateTimeOffset CreatedUtc,
	string OriginHostId,
	string HostSchemaVersion,
	string HostPlatform,
	string? Reason,
	IReadOnlyList<CanonicalSnapshotItemEntry> Items,
	string PayloadSha256)
{
	public const int CurrentFormatVersion = 1;

	/// <summary>
	/// Computes the deterministic SHA-256 digest over the ordered manifest item descriptors.
	/// </summary>
	public static string ComputePayloadSha256(IReadOnlyList<CanonicalSnapshotItemEntry> sortedItems)
	{
		ArgumentNullException.ThrowIfNull(sortedItems);

		var builder = new StringBuilder(sortedItems.Count * 96);
		foreach (var item in sortedItems)
		{
			builder.Append(item.RelativePathUnderData);
			builder.Append('\0');
			builder.Append(item.SizeBytes);
			builder.Append('\0');
			builder.Append(item.Sha256);
			builder.Append('\n');
		}

		var hash = SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()));
		return Convert.ToHexStringLower(hash);
	}
}

/// <summary>
/// A single syncable file and its verified content inside a <see cref="CanonicalSnapshot"/>.
/// </summary>
public sealed record CanonicalSnapshotItem(
	string RelativePathUnderData,
	ReadOnlyMemory<byte> Content,
	string Sha256,
	long SizeBytes);

/// <summary>
/// Immutable, schema-validated, exclusion-checked snapshot of Macro Deck's syncable <c>data/</c> directory.
/// </summary>
public sealed record CanonicalSnapshot(
	CanonicalSnapshotManifest Manifest,
	IReadOnlyList<CanonicalSnapshotItem> Items)
{
	public long TotalUncompressedBytes
	{
		get
		{
			long total = 0;
			foreach (var item in Items)
			{
				total += item.SizeBytes;
			}

			return total;
		}
	}
}
