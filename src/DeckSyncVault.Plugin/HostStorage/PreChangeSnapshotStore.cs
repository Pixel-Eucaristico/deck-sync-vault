using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using DeckSyncVault.Plugin.Snapshots;
using Microsoft.Extensions.Options;

namespace DeckSyncVault.Plugin.HostStorage;

/// <summary>
/// Manifest entry describing a single API-captured entity stored inside a pre-change snapshot archive.
/// </summary>
public sealed record SnapshotManifestEntry(
	string ArchivePath,
	string Sha256,
	long SizeBytes);

/// <summary>
/// Manifest persisted alongside each pre-change snapshot archive under plugin-private storage.
/// </summary>
public sealed record SnapshotManifest(
	int SnapshotFormatVersion,
	string SnapshotId,
	DateTimeOffset CreatedAtUtc,
	string HostContractVersion,
	string? Reason,
	int FileCount,
	long TotalBytes,
	IReadOnlyList<SnapshotManifestEntry> Entries);

/// <summary>
/// Result returned after creating and verifying a dated pre-change snapshot.
/// </summary>
public sealed record PreChangeSnapshotResult(
	string SnapshotId,
	string SnapshotDirectory,
	string ArchiveFilePath,
	string ManifestFilePath,
	DateTimeOffset CreatedAtUtc,
	string HostContractVersion,
	int FileCount,
	long TotalBytes,
	bool VerifiedZeroExclusions);

/// <summary>
/// Stores and verifies dated pre-change snapshots of API-captured Macro Deck state strictly inside
/// Deck Sync Vault's own plugin-private storage (<c>MACRO_DECK_PLUGIN_DATA_DIRECTORY/snapshots/</c>)
/// without ever reading or writing Macro Deck's <c>data/</c> folder (INV-1, INV-4).
/// </summary>
public sealed class PreChangeSnapshotStore : IDisposable
{
	public const int CurrentSnapshotFormatVersion = 1;
	public const string ArchiveFileName = "payload.zip";
	public const string ManifestFileName = "snapshot-manifest.json";

	private static readonly JsonSerializerOptions JsonOptions = new()
	{
		WriteIndented = true,
		PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
	};

	private readonly HostPathResolver _pathResolver;
	private readonly HostStorageOptions _options;
	private readonly TimeProvider _timeProvider;
	private readonly SemaphoreSlim _gate = new(1, 1);

	public PreChangeSnapshotStore(
		HostPathResolver pathResolver,
		IOptions<HostStorageOptions> options,
		TimeProvider timeProvider)
	{
		_pathResolver = pathResolver;
		_options = options.Value;
		_timeProvider = timeProvider;
	}

	/// <summary>
	/// Writes a dated snapshot from API-captured entities into plugin-private storage and verifies
	/// zero excluded paths or secret patterns appear in the written archive or manifest.
	/// </summary>
	public async Task<PreChangeSnapshotResult> CreateSnapshotAsync(
		HostInspectionResult inspection,
		string? reason = null,
		CancellationToken cancellationToken = default)
	{
		ArgumentNullException.ThrowIfNull(inspection);
		cancellationToken.ThrowIfCancellationRequested();

		await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			var snapshotRoot = _pathResolver.ResolveSnapshotRootDirectory();
			Directory.CreateDirectory(snapshotRoot);

			var createdAtUtc = _timeProvider.GetUtcNow().ToUniversalTime();
			var snapshotId = Guid.NewGuid().ToString("N")[..12];
			var folderName = string.Create(
				CultureInfo.InvariantCulture,
				$"{createdAtUtc:yyyyMMddTHHmmssfffffffZ}_{snapshotId}");

			var stagingDirectory = Path.Combine(snapshotRoot, $".staging-{snapshotId}");
			var finalDirectory = Path.Combine(snapshotRoot, folderName);

			try
			{
				Directory.CreateDirectory(stagingDirectory);

				var stagingArchivePath = Path.Combine(stagingDirectory, ArchiveFileName);
				var stagingManifestPath = Path.Combine(stagingDirectory, ManifestFileName);

				var manifestEntries = await WriteArchiveAsync(
					stagingArchivePath,
					inspection.SyncableItems,
					cancellationToken).ConfigureAwait(false);

				var totalBytes = manifestEntries.Sum(static entry => entry.SizeBytes);
				var sanitizedReason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();

				var manifest = new SnapshotManifest(
					CurrentSnapshotFormatVersion,
					snapshotId,
					createdAtUtc,
					inspection.ContractVersion,
					sanitizedReason,
					manifestEntries.Count,
					totalBytes,
					manifestEntries);

				var manifestJson = JsonSerializer.Serialize(manifest, JsonOptions);
				await File.WriteAllTextAsync(stagingManifestPath, manifestJson, cancellationToken)
					.ConfigureAwait(false);

				await VerifyWrittenSnapshotAsync(stagingArchivePath, stagingManifestPath, cancellationToken)
					.ConfigureAwait(false);

				Directory.Move(stagingDirectory, finalDirectory);

				EnforceRetentionLimit(snapshotRoot);

				return new PreChangeSnapshotResult(
					snapshotId,
					finalDirectory,
					Path.Combine(finalDirectory, ArchiveFileName),
					Path.Combine(finalDirectory, ManifestFileName),
					createdAtUtc,
					inspection.ContractVersion,
					manifestEntries.Count,
					totalBytes,
					VerifiedZeroExclusions: true);
			}
			catch
			{
				AtomicFileOperations.TryDeleteDirectory(stagingDirectory);
				throw;
			}
		}
		finally
		{
			_gate.Release();
		}
	}

	/// <summary>
	/// Lists completed snapshot directories ordered from newest to oldest.
	/// </summary>
	public IReadOnlyList<string> ListSnapshotDirectories()
	{
		_gate.Wait();
		try
		{
			var snapshotRoot = _pathResolver.ResolveSnapshotRootDirectory();
			if (!Directory.Exists(snapshotRoot))
			{
				return [];
			}

			return Directory
				.EnumerateDirectories(snapshotRoot)
				.Where(static dir => !Path.GetFileName(dir).StartsWith(".staging-", StringComparison.Ordinal))
				.OrderByDescending(Path.GetFileName, StringComparer.Ordinal)
				.ToArray();
		}
		finally
		{
			_gate.Release();
		}
	}

	/// <summary>
	/// Verifies an existing snapshot folder against INV-4 exclusion and secret-scan rules.
	/// </summary>
	public static async Task VerifySnapshotDirectoryAsync(
		string snapshotDirectory,
		CancellationToken cancellationToken = default)
	{
		var archivePath = Path.Combine(snapshotDirectory, ArchiveFileName);
		var manifestPath = Path.Combine(snapshotDirectory, ManifestFileName);
		await VerifyWrittenSnapshotAsync(archivePath, manifestPath, cancellationToken).ConfigureAwait(false);
	}

	/// <summary>
	/// Loads and cryptographically verifies all canonical entity items from a pre-change snapshot archive
	/// so they can be restored live via <see cref="LiveMcpDeckApplier"/> with zero disk writes to Macro Deck.
	/// </summary>
	public async Task<(SnapshotManifest Manifest, IReadOnlyList<CanonicalSnapshotItem> Items)> LoadSnapshotItemsAsync(
		string snapshotDirectory,
		CancellationToken cancellationToken = default)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(snapshotDirectory);
		cancellationToken.ThrowIfCancellationRequested();

		await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			if (!Directory.Exists(snapshotDirectory))
			{
				throw new DirectoryNotFoundException(
					$"Pre-change snapshot directory '{snapshotDirectory}' was not found.");
			}

			var archivePath = Path.Combine(snapshotDirectory, ArchiveFileName);
			var manifestPath = Path.Combine(snapshotDirectory, ManifestFileName);

			await VerifyWrittenSnapshotAsync(archivePath, manifestPath, cancellationToken).ConfigureAwait(false);

			var manifestText = await File.ReadAllTextAsync(manifestPath, cancellationToken).ConfigureAwait(false);
			var manifest = JsonSerializer.Deserialize<SnapshotManifest>(manifestText, JsonOptions)
				?? throw new InvalidDataException("Snapshot manifest could not be deserialized.");

			var manifestByArchivePath = new Dictionary<string, SnapshotManifestEntry>(StringComparer.OrdinalIgnoreCase);
			foreach (var manifestEntry in manifest.Entries)
			{
				var normalizedManifestPath = HostExclusionPolicy.NormalizeRelativePath(manifestEntry.ArchivePath);
				if (HostExclusionPolicy.IsExcludedArchiveEntry(normalizedManifestPath))
				{
					throw new SnapshotLeakDetectedException(
						$"Refused to load excluded snapshot entry '{manifestEntry.ArchivePath}' (INV-4).");
				}

				if (!manifestByArchivePath.TryAdd(normalizedManifestPath, manifestEntry))
				{
					throw new InvalidDataException(
						$"Snapshot manifest contains duplicate entry '{manifestEntry.ArchivePath}'.");
				}
			}

			var loadedItems = new List<CanonicalSnapshotItem>(manifest.Entries.Count);
			var seenArchivePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

			await using var stream = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read);
			using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: false);

			foreach (var zipEntry in archive.Entries)
			{
				cancellationToken.ThrowIfCancellationRequested();

				var normalizedEntryPath = HostExclusionPolicy.NormalizeRelativePath(zipEntry.FullName);
				if (HostExclusionPolicy.IsExcludedArchiveEntry(normalizedEntryPath))
				{
					throw new SnapshotLeakDetectedException(
						$"Refused to load excluded archive entry '{zipEntry.FullName}' (INV-4).");
				}

				if (!seenArchivePaths.Add(normalizedEntryPath))
				{
					throw new InvalidDataException(
						$"Snapshot archive contains duplicate entry '{zipEntry.FullName}'.");
				}

				if (!manifestByArchivePath.TryGetValue(normalizedEntryPath, out var manifestEntry))
				{
					throw new InvalidDataException(
						$"Snapshot archive contains entry '{zipEntry.FullName}' not recorded in manifest.");
				}

				await using var entryStream = zipEntry.Open();
				using var memory = new MemoryStream();
				await entryStream.CopyToAsync(memory, cancellationToken).ConfigureAwait(false);
				var bytes = memory.ToArray();

				var actualSha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
				if (!string.Equals(actualSha256, manifestEntry.Sha256, StringComparison.OrdinalIgnoreCase))
				{
					throw new InvalidDataException(
						$"SHA-256 mismatch for snapshot entry '{zipEntry.FullName}': expected '{manifestEntry.Sha256}', got '{actualSha256}'.");
				}

				var relativeUnderData = normalizedEntryPath["data/".Length..];
				loadedItems.Add(new CanonicalSnapshotItem(relativeUnderData, bytes, actualSha256, bytes.LongLength));
			}

			if (seenArchivePaths.Count != manifest.Entries.Count)
			{
				throw new InvalidDataException(
					$"Snapshot archive entry count ({seenArchivePaths.Count}) did not match manifest ({manifest.Entries.Count}).");
			}

			loadedItems.Sort(static (left, right) =>
				string.CompareOrdinal(left.RelativePathUnderData, right.RelativePathUnderData));

			return (manifest, loadedItems);
		}
		finally
		{
			_gate.Release();
		}
	}

	public void Dispose() => _gate.Dispose();

	private static async Task<IReadOnlyList<SnapshotManifestEntry>> WriteArchiveAsync(
		string archivePath,
		IReadOnlyList<CanonicalSnapshotItem> items,
		CancellationToken cancellationToken)
	{
		var entries = new List<SnapshotManifestEntry>(items.Count);

		await using var archiveStream = new FileStream(
			archivePath,
			FileMode.CreateNew,
			FileAccess.ReadWrite,
			FileShare.None);

		using var archive = new ZipArchive(archiveStream, ZipArchiveMode.Create, leaveOpen: true);

		foreach (var item in items)
		{
			cancellationToken.ThrowIfCancellationRequested();

			var archiveEntryPath = $"data/{item.RelativePathUnderData}";
			if (HostExclusionPolicy.IsExcludedArchiveEntry(archiveEntryPath))
			{
				throw new SnapshotLeakDetectedException(
					$"Refused to write excluded path '{archiveEntryPath}' into pre-change snapshot.");
			}

			var zipEntry = archive.CreateEntry(archiveEntryPath, CompressionLevel.Fastest);
			await using var entryStream = zipEntry.Open();
			await entryStream.WriteAsync(item.Content, cancellationToken).ConfigureAwait(false);

			var digest = Convert.ToHexStringLower(SHA256.HashData(item.Content.Span));
			entries.Add(new SnapshotManifestEntry(archiveEntryPath, digest, item.Content.Length));
		}

		return entries;
	}

	private static async Task VerifyWrittenSnapshotAsync(
		string archivePath,
		string manifestPath,
		CancellationToken cancellationToken)
	{
		if (!File.Exists(archivePath) || !File.Exists(manifestPath))
		{
			throw new SnapshotLeakDetectedException("Snapshot archive or manifest is missing after write.");
		}

		var manifestText = await File.ReadAllTextAsync(manifestPath, cancellationToken).ConfigureAwait(false);
		if (HostExclusionPolicy.ContainsSensitiveContent(manifestText))
		{
			throw new SnapshotLeakDetectedException("Snapshot manifest matched a forbidden secret pattern (INV-4).");
		}

		var manifest = JsonSerializer.Deserialize<SnapshotManifest>(manifestText, JsonOptions)
			?? throw new SnapshotLeakDetectedException("Snapshot manifest could not be parsed after write.");

		foreach (var entry in manifest.Entries)
		{
			if (HostExclusionPolicy.IsExcludedArchiveEntry(entry.ArchivePath))
			{
				throw new SnapshotLeakDetectedException(
					$"Snapshot manifest recorded an excluded path '{entry.ArchivePath}' (INV-4).");
			}
		}

		await using var stream = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read);
		using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: false);

		foreach (var entry in archive.Entries)
		{
			cancellationToken.ThrowIfCancellationRequested();

			if (HostExclusionPolicy.IsExcludedArchiveEntry(entry.FullName))
			{
				throw new SnapshotLeakDetectedException(
					$"Snapshot archive contains excluded entry '{entry.FullName}' (INV-4).");
			}

			if (!HostExclusionPolicy.IsTextInspectableFile(entry.FullName))
			{
				continue;
			}

			await using var entryStream = entry.Open();
			if (await HostExclusionPolicy.ContainsSensitiveContentAsync(entryStream, cancellationToken).ConfigureAwait(false))
			{
				throw new SnapshotLeakDetectedException(
					$"Snapshot entry '{entry.FullName}' matched a forbidden secret pattern (INV-4).");
			}
		}
	}

	private void EnforceRetentionLimit(string snapshotRoot)
	{
		var limit = Math.Max(1, _options.MaxRetainedSnapshots);
		var directories = Directory
			.EnumerateDirectories(snapshotRoot)
			.Where(static dir => !Path.GetFileName(dir).StartsWith(".staging-", StringComparison.Ordinal))
			.OrderByDescending(Path.GetFileName, StringComparer.Ordinal)
			.ToArray();

		for (var i = limit; i < directories.Length; i++)
		{
			AtomicFileOperations.TryDeleteDirectory(directories[i]);
		}
	}
}
