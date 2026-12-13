using System.Globalization;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using DeckSyncVault.Plugin.HostStorage;

namespace DeckSyncVault.Plugin.Snapshots;

/// <summary>
/// Captures, serializes, and verifies deterministic <see cref="CanonicalSnapshot"/> bundles from
/// Macro Deck's syncable <c>data/</c> directory while enforcing INV-4 and INV-5.
/// </summary>
public sealed class CanonicalSnapshotPackager
{
	/// <summary>
	/// Maximum decompressed payload size allowed when opening an untrusted snapshot (128 MiB anti zip-bomb limit).
	/// </summary>
	public const long MaxDecompressedPayloadBytes = 128L * 1024 * 1024;

	private static readonly JsonSerializerOptions SerializerOptions = new()
	{
		PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
		WriteIndented = false,
	};

	private readonly HostStateAdapter _hostStateAdapter;
	private readonly TimeProvider _timeProvider;

	public CanonicalSnapshotPackager(HostStateAdapter hostStateAdapter, TimeProvider timeProvider)
	{
		_hostStateAdapter = hostStateAdapter ?? throw new ArgumentNullException(nameof(hostStateAdapter));
		_timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
	}

	/// <summary>
	/// Validates the Macro Deck host schema (INV-5), reads only syncable <c>data/</c> files,
	/// scans for accidental secret leaks (INV-4), and builds a deterministic <see cref="CanonicalSnapshot"/>.
	/// </summary>
	public async Task<CanonicalSnapshot> CaptureFromHostAsync(
		string originHostId,
		string? reason = null,
		CancellationToken cancellationToken = default)
	{
		var sanitizedOrigin = ValidateOriginHostId(originHostId);
		var inspection = await _hostStateAdapter.InspectHostAsync(cancellationToken).ConfigureAwait(false);

		var rawItems = new List<(string RelativePathUnderData, ReadOnlyMemory<byte> Content)>(inspection.SyncableFiles.Count);
		foreach (var entry in inspection.SyncableFiles)
		{
			cancellationToken.ThrowIfCancellationRequested();

			if (!HostExclusionPolicy.IsSyncableDataRelativePath(entry.RelativePathUnderData))
			{
				throw new SnapshotLeakDetectedException(
					$"Snapshot candidate '{entry.RelativePathUnderData}' violates INV-4 exclusion policy.");
			}

			var bytes = await ReadFileSharedAsync(entry.FullPath, cancellationToken).ConfigureAwait(false);
			rawItems.Add((entry.RelativePathUnderData, bytes));
		}

		var createdUtc = _timeProvider.GetUtcNow().ToUniversalTime();
		var snapshotId = GenerateSnapshotId(createdUtc);
		var hostPlatform = ResolveCurrentPlatformRid();

		return await BuildFromItemsAsync(
				snapshotId,
				createdUtc,
				sanitizedOrigin,
				inspection.FormatMetadata.LatestMigrationId,
				hostPlatform,
				rawItems,
				reason,
				cancellationToken)
			.ConfigureAwait(false);
	}

	/// <summary>
	/// Builds a deterministic <see cref="CanonicalSnapshot"/> from raw relative paths and bytes,
	/// enforcing INV-4 path exclusions, secret scanning, duplicate rejection, and per-item SHA-256 hashing.
	/// </summary>
	public static async Task<CanonicalSnapshot> BuildFromItemsAsync(
		string snapshotId,
		DateTimeOffset createdUtc,
		string originHostId,
		string hostSchemaVersion,
		string hostPlatform,
		IReadOnlyList<(string RelativePathUnderData, ReadOnlyMemory<byte> Content)> rawItems,
		string? reason = null,
		CancellationToken cancellationToken = default)
	{
		if (string.IsNullOrWhiteSpace(snapshotId))
		{
			throw new ArgumentException("Snapshot ID must not be empty.", nameof(snapshotId));
		}

		var sanitizedOrigin = ValidateOriginHostId(originHostId);
		if (string.IsNullOrWhiteSpace(hostSchemaVersion))
		{
			throw new ArgumentException("Host schema version must not be empty.", nameof(hostSchemaVersion));
		}

		if (string.IsNullOrWhiteSpace(hostPlatform))
		{
			throw new ArgumentException("Host platform must not be empty.", nameof(hostPlatform));
		}

		ArgumentNullException.ThrowIfNull(rawItems);

		var normalizedItems = new List<CanonicalSnapshotItem>(rawItems.Count);
		var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

		foreach (var (rawPath, content) in rawItems)
		{
			cancellationToken.ThrowIfCancellationRequested();

			var normalizedPath = HostExclusionPolicy.NormalizeRelativePath(rawPath);
			if (!HostExclusionPolicy.IsSyncableDataRelativePath(normalizedPath))
			{
				throw new SnapshotLeakDetectedException(
					$"Snapshot candidate '{rawPath}' is excluded or outside Macro Deck's syncable 'data/' scope (INV-4).");
			}

			if (!seenPaths.Add(normalizedPath))
			{
				throw new SnapshotFormatException($"Duplicate snapshot entry path '{normalizedPath}'.");
			}

			if (HostExclusionPolicy.IsTextInspectableFile(normalizedPath))
			{
				await VerifyNoSensitiveContentAsync(normalizedPath, content, cancellationToken).ConfigureAwait(false);
			}

			var digest = Convert.ToHexStringLower(SHA256.HashData(content.Span));
			normalizedItems.Add(new CanonicalSnapshotItem(normalizedPath, content.ToArray(), digest, content.Length));
		}

		normalizedItems.Sort(static (left, right) =>
			string.CompareOrdinal(left.RelativePathUnderData, right.RelativePathUnderData));

		var entries = normalizedItems
			.Select(static item => new CanonicalSnapshotItemEntry(item.RelativePathUnderData, item.SizeBytes, item.Sha256))
			.ToArray();

		var payloadSha256 = CanonicalSnapshotManifest.ComputePayloadSha256(entries);
		var manifest = new CanonicalSnapshotManifest(
			CanonicalSnapshotManifest.CurrentFormatVersion,
			snapshotId.Trim(),
			createdUtc.ToUniversalTime(),
			sanitizedOrigin,
			hostSchemaVersion.Trim(),
			hostPlatform.Trim(),
			string.IsNullOrWhiteSpace(reason) ? null : reason.Trim(),
			entries,
			payloadSha256);

		return new CanonicalSnapshot(manifest, normalizedItems);
	}

	/// <summary>
	/// Serializes a <see cref="CanonicalSnapshot"/> into a deterministic GZip-compressed UTF-8 JSON payload.
	/// </summary>
	public static byte[] SerializeCompressedPayload(CanonicalSnapshot snapshot)
	{
		ArgumentNullException.ThrowIfNull(snapshot);

		var dto = new CanonicalSnapshotPayloadDto(
			snapshot.Manifest,
			snapshot.Items
				.Select(static item => new CanonicalSnapshotPayloadItemDto(
					item.RelativePathUnderData,
					item.SizeBytes,
					item.Sha256,
					Convert.ToBase64String(item.Content.Span)))
				.ToArray());

		var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(dto, SerializerOptions);

		using var output = new MemoryStream();
		using (var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
		{
			gzip.Write(jsonBytes, 0, jsonBytes.Length);
		}

		return output.ToArray();
	}

	/// <summary>
	/// Decompresses, deserializes, and strictly verifies a canonical snapshot payload against format,
	/// SHA-256 digest, and INV-4 exclusion and secret-leak rules.
	/// </summary>
	public static async Task<CanonicalSnapshot> DeserializeAndVerifyCompressedPayloadAsync(
		ReadOnlyMemory<byte> compressedPayload,
		string? expectedPayloadSha256 = null,
		CancellationToken cancellationToken = default)
	{
		if (compressedPayload.IsEmpty)
		{
			throw new SnapshotFormatException("Snapshot payload is empty.");
		}

		byte[] decompressedBytes;
		try
		{
			using var input = new MemoryStream(compressedPayload.ToArray(), writable: false);
			using var gzip = new GZipStream(input, CompressionMode.Decompress);
			using var output = new MemoryStream();
			var buffer = new byte[81920];
			long totalRead = 0;

			while (true)
			{
				cancellationToken.ThrowIfCancellationRequested();
				var read = await gzip.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
				if (read == 0)
				{
					break;
				}

				totalRead += read;
				if (totalRead > MaxDecompressedPayloadBytes)
				{
					throw new SnapshotFormatException(
						$"Decompressed snapshot payload exceeds maximum limit of {MaxDecompressedPayloadBytes} bytes.");
				}

				output.Write(buffer, 0, read);
			}

			decompressedBytes = output.ToArray();
		}
		catch (SnapshotFormatException)
		{
			throw;
		}
		catch (Exception ex) when (ex is InvalidDataException or IOException)
		{
			throw new SnapshotFormatException("Snapshot payload is not a valid GZip stream.", ex);
		}

		CanonicalSnapshotPayloadDto? dto;
		try
		{
			dto = JsonSerializer.Deserialize<CanonicalSnapshotPayloadDto>(decompressedBytes, SerializerOptions);
		}
		catch (JsonException ex)
		{
			throw new SnapshotFormatException("Snapshot payload JSON is malformed.", ex);
		}

		if (dto?.Manifest is null || dto.Items is null)
		{
			throw new SnapshotFormatException("Snapshot payload is missing required manifest or items.");
		}

		if (dto.Manifest.FormatVersion != CanonicalSnapshotManifest.CurrentFormatVersion)
		{
			throw new SnapshotFormatException(
				$"Unsupported canonical snapshot format version {dto.Manifest.FormatVersion}.");
		}

		if (string.IsNullOrWhiteSpace(dto.Manifest.SnapshotId)
			|| string.IsNullOrWhiteSpace(dto.Manifest.OriginHostId)
			|| string.IsNullOrWhiteSpace(dto.Manifest.HostSchemaVersion)
			|| string.IsNullOrWhiteSpace(dto.Manifest.HostPlatform)
			|| dto.Manifest.Items is null)
		{
			throw new SnapshotFormatException("Snapshot manifest is missing required metadata fields.");
		}

		if (dto.Manifest.Items.Count != dto.Items.Length)
		{
			throw new SnapshotFormatException(
				$"Snapshot item count mismatch: manifest lists {dto.Manifest.Items.Count}, payload contains {dto.Items.Length}.");
		}

		var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		var verifiedItems = new List<CanonicalSnapshotItem>(dto.Items.Length);
		var verifiedEntries = new List<CanonicalSnapshotItemEntry>(dto.Items.Length);
		string? previousPath = null;

		for (var i = 0; i < dto.Items.Length; i++)
		{
			cancellationToken.ThrowIfCancellationRequested();

			var manifestEntry = dto.Manifest.Items[i];
			var payloadItem = dto.Items[i];

			if (!string.Equals(manifestEntry.RelativePathUnderData, payloadItem.RelativePathUnderData, StringComparison.Ordinal))
			{
				throw new SnapshotFormatException(
					$"Snapshot manifest path '{manifestEntry.RelativePathUnderData}' does not match payload item '{payloadItem.RelativePathUnderData}'.");
			}

			var normalizedPath = HostExclusionPolicy.NormalizeRelativePath(payloadItem.RelativePathUnderData);
			if (!string.Equals(normalizedPath, payloadItem.RelativePathUnderData, StringComparison.Ordinal)
				|| !HostExclusionPolicy.IsSyncableDataRelativePath(normalizedPath))
			{
				throw new SnapshotLeakDetectedException(
					$"Restored snapshot item '{payloadItem.RelativePathUnderData}' violates INV-4 path containment.");
			}

			if (!seenPaths.Add(normalizedPath))
			{
				throw new SnapshotFormatException($"Duplicate snapshot entry path '{normalizedPath}'.");
			}

			if (previousPath is not null && string.CompareOrdinal(previousPath, normalizedPath) >= 0)
			{
				throw new SnapshotFormatException("Snapshot items are not in deterministic ordinal order.");
			}

			previousPath = normalizedPath;

			byte[] contentBytes;
			try
			{
				contentBytes = Convert.FromBase64String(payloadItem.ContentBase64 ?? string.Empty);
			}
			catch (FormatException ex)
			{
				throw new SnapshotFormatException($"Snapshot item '{normalizedPath}' has invalid base64 content.", ex);
			}

			if (contentBytes.LongLength != payloadItem.SizeBytes || contentBytes.LongLength != manifestEntry.SizeBytes)
			{
				throw new SnapshotFormatException(
					$"Snapshot item '{normalizedPath}' size mismatch: expected {manifestEntry.SizeBytes}, got {contentBytes.LongLength}.");
			}

			var actualSha256 = Convert.ToHexStringLower(SHA256.HashData(contentBytes));
			if (!string.Equals(actualSha256, payloadItem.Sha256, StringComparison.OrdinalIgnoreCase)
				|| !string.Equals(actualSha256, manifestEntry.Sha256, StringComparison.OrdinalIgnoreCase))
			{
				throw new SnapshotFormatException(
					$"Snapshot item '{normalizedPath}' SHA-256 verification failed: expected '{manifestEntry.Sha256}', got '{actualSha256}'.");
			}

			if (HostExclusionPolicy.IsTextInspectableFile(normalizedPath))
			{
				await VerifyNoSensitiveContentAsync(normalizedPath, contentBytes, cancellationToken).ConfigureAwait(false);
			}

			verifiedItems.Add(new CanonicalSnapshotItem(normalizedPath, contentBytes, actualSha256, contentBytes.LongLength));
			verifiedEntries.Add(new CanonicalSnapshotItemEntry(normalizedPath, contentBytes.LongLength, actualSha256));
		}

		var computedPayloadSha256 = CanonicalSnapshotManifest.ComputePayloadSha256(verifiedEntries);
		if (!string.Equals(computedPayloadSha256, dto.Manifest.PayloadSha256, StringComparison.OrdinalIgnoreCase))
		{
			throw new SnapshotFormatException(
				$"Snapshot payload SHA-256 mismatch: manifest recorded '{dto.Manifest.PayloadSha256}', computed '{computedPayloadSha256}'.");
		}

		if (!string.IsNullOrWhiteSpace(expectedPayloadSha256)
			&& !string.Equals(computedPayloadSha256, expectedPayloadSha256, StringComparison.OrdinalIgnoreCase))
		{
			throw new SnapshotFormatException(
				$"Envelope payload SHA-256 '{expectedPayloadSha256}' does not match verified payload '{computedPayloadSha256}'.");
		}

		var verifiedManifest = dto.Manifest with
		{
			CreatedUtc = dto.Manifest.CreatedUtc.ToUniversalTime(),
			Items = verifiedEntries,
			PayloadSha256 = computedPayloadSha256,
		};

		return new CanonicalSnapshot(verifiedManifest, verifiedItems);
	}

	private static async Task<byte[]> ReadFileSharedAsync(string fullPath, CancellationToken cancellationToken)
	{
		await using var stream = new FileStream(
			fullPath,
			FileMode.Open,
			FileAccess.Read,
			FileShare.ReadWrite,
			bufferSize: 81920,
			FileOptions.Asynchronous);
		using var memory = new MemoryStream();
		await stream.CopyToAsync(memory, cancellationToken).ConfigureAwait(false);
		return memory.ToArray();
	}

	private static async Task VerifyNoSensitiveContentAsync(
		string normalizedPath,
		ReadOnlyMemory<byte> content,
		CancellationToken cancellationToken)
	{
		using var stream = new MemoryStream(content.ToArray(), writable: false);
		if (await HostExclusionPolicy.ContainsSensitiveContentAsync(stream, cancellationToken).ConfigureAwait(false))
		{
			throw new SnapshotLeakDetectedException(
				$"Snapshot item '{normalizedPath}' contains sensitive secret material and cannot be packaged (INV-4).");
		}
	}

	private static string GenerateSnapshotId(DateTimeOffset createdUtc) =>
		$"{createdUtc.ToUniversalTime().ToString("yyyyMMddTHHmmssZ", CultureInfo.InvariantCulture)}-{Guid.NewGuid().ToString("N")[..8]}";

	private static string ValidateOriginHostId(string originHostId)
	{
		if (string.IsNullOrWhiteSpace(originHostId))
		{
			throw new ArgumentException("Origin host ID must not be empty.", nameof(originHostId));
		}

		var trimmed = originHostId.Trim();
		if (trimmed.Length > 128)
		{
			throw new ArgumentException("Origin host ID must not exceed 128 characters.", nameof(originHostId));
		}

		return trimmed;
	}

	private static string ResolveCurrentPlatformRid()
	{
		if (OperatingSystem.IsWindows())
		{
			return RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "win-arm64" : "win-x64";
		}

		if (OperatingSystem.IsMacOS())
		{
			return RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "osx-arm64" : "osx-x64";
		}

		return RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "linux-arm64" : "linux-x64";
	}

	private sealed record CanonicalSnapshotPayloadDto(
		CanonicalSnapshotManifest Manifest,
		CanonicalSnapshotPayloadItemDto[] Items);

	private sealed record CanonicalSnapshotPayloadItemDto(
		string RelativePathUnderData,
		long SizeBytes,
		string Sha256,
		string ContentBase64);
}
