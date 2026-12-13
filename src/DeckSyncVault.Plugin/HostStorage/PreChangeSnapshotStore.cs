using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace DeckSyncVault.Plugin.HostStorage;

/// <summary>
/// Manifest entry describing a single file stored inside a pre-change snapshot archive.
/// </summary>
public sealed record SnapshotManifestEntry(
	string ArchivePath,
	string Sha256,
	long SizeBytes);

/// <summary>
/// Manifest persisted alongside each pre-change snapshot archive.
/// </summary>
public sealed record SnapshotManifest(
	int SnapshotFormatVersion,
	string SnapshotId,
	DateTimeOffset CreatedAtUtc,
	string HostLatestMigrationId,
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
	string HostLatestMigrationId,
	int FileCount,
	long TotalBytes,
	bool VerifiedZeroExclusions);

/// <summary>
/// Creates dated, verified pre-change snapshots of syncable Macro Deck state under
/// <c>MACRO_DECK_PLUGIN_DATA_DIRECTORY</c> (INV-1, INV-4).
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
	/// Writes a dated snapshot for a previously schema-validated host inspection and verifies zero excluded
	/// paths or secrets appear in the written archive or manifest.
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
					inspection.SyncableFiles,
					cancellationToken).ConfigureAwait(false);

				var totalBytes = manifestEntries.Sum(static entry => entry.SizeBytes);
				var sanitizedReason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();

				var manifest = new SnapshotManifest(
					CurrentSnapshotFormatVersion,
					snapshotId,
					createdAtUtc,
					inspection.FormatMetadata.LatestMigrationId,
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
					inspection.FormatMetadata.LatestMigrationId,
					manifestEntries.Count,
					totalBytes,
					VerifiedZeroExclusions: true);
			}
			catch
			{
				TryDeleteDirectory(stagingDirectory);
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
	/// Restores all syncable files under <paramref name="targetDataDirectory"/> from a verified pre-change
	/// snapshot, removing orphaned syncable files added after the snapshot while leaving excluded host files
	/// (<c>keys/</c>, <c>companion-app/</c>, <c>database.db</c>, <c>secret-approvals/</c>, <c>icons/staging/</c>)
	/// untouched (INV-3, INV-4).
	/// </summary>
	public async Task<SnapshotRestoreResult> RestoreSnapshotAsync(
		string snapshotDirectory,
		string targetDataDirectory,
		IReadOnlyCollection<string>? additionalOrphanRelativePaths = null,
		CancellationToken cancellationToken = default)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(snapshotDirectory);
		ArgumentException.ThrowIfNullOrWhiteSpace(targetDataDirectory);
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
			var snapshotRelativePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

			foreach (var manifestEntry in manifest.Entries)
			{
				var normalizedManifestPath = HostExclusionPolicy.NormalizeRelativePath(manifestEntry.ArchivePath);
				if (HostExclusionPolicy.IsExcludedArchiveEntry(normalizedManifestPath))
				{
					throw new SnapshotLeakDetectedException(
						$"Refused to restore excluded snapshot entry '{manifestEntry.ArchivePath}' (INV-4).");
				}

				if (!manifestByArchivePath.TryAdd(normalizedManifestPath, manifestEntry))
				{
					throw new InvalidDataException(
						$"Snapshot manifest contains duplicate entry '{manifestEntry.ArchivePath}'.");
				}
			}

			// Pre-flight verification pass BEFORE modifying any file under targetDataDirectory:
			// verify non-excluded paths, unique normalized archive entries, manifest membership,
			// destination path containment, SHA-256 digests, and exact entry count.
			await using (var preflightStream = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read))
			using (var preflightArchive = new ZipArchive(preflightStream, ZipArchiveMode.Read, leaveOpen: false))
			{
				var seenArchivePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

				foreach (var zipEntry in preflightArchive.Entries)
				{
					cancellationToken.ThrowIfCancellationRequested();

					var normalizedEntryPath = HostExclusionPolicy.NormalizeRelativePath(zipEntry.FullName);
					if (HostExclusionPolicy.IsExcludedArchiveEntry(normalizedEntryPath))
					{
						throw new SnapshotLeakDetectedException(
							$"Refused to restore excluded archive entry '{zipEntry.FullName}' (INV-4).");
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

					var relativeUnderData = normalizedEntryPath["data/".Length..];
					_ = AtomicFileOperations.ResolveSyncableDestinationPath(targetDataDirectory, relativeUnderData);

					await using var entryStream = zipEntry.Open();
					var actualHashBytes = await SHA256.HashDataAsync(entryStream, cancellationToken)
						.ConfigureAwait(false);
					var actualSha256 = Convert.ToHexStringLower(actualHashBytes);
					if (!string.Equals(actualSha256, manifestEntry.Sha256, StringComparison.OrdinalIgnoreCase))
					{
						throw new InvalidDataException(
							$"Pre-flight SHA-256 mismatch for snapshot entry '{zipEntry.FullName}': expected '{manifestEntry.Sha256}', got '{actualSha256}'.");
					}
				}

				if (seenArchivePaths.Count != manifest.Entries.Count)
				{
					throw new InvalidDataException(
						$"Snapshot archive entry count ({seenArchivePaths.Count}) did not match manifest ({manifest.Entries.Count}).");
				}
			}

			Directory.CreateDirectory(targetDataDirectory);

			var restoredFiles = new List<(string DestinationPath, string ExpectedSha256)>(manifest.Entries.Count);

			await using (var archiveStream = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read))
			using (var archive = new ZipArchive(archiveStream, ZipArchiveMode.Read, leaveOpen: false))
			{
				foreach (var zipEntry in archive.Entries)
				{
					cancellationToken.ThrowIfCancellationRequested();

					var normalizedEntryPath = HostExclusionPolicy.NormalizeRelativePath(zipEntry.FullName);
					var manifestEntry = manifestByArchivePath[normalizedEntryPath];
					var relativeUnderData = normalizedEntryPath["data/".Length..];
					var destinationPath = AtomicFileOperations.ResolveSyncableDestinationPath(
						targetDataDirectory,
						relativeUnderData);

					await using var entryStream = zipEntry.Open();
					await AtomicFileOperations.WriteStreamAtomicallyWithSha256Async(
						destinationPath,
						entryStream,
						manifestEntry.Sha256,
						tempTag: "restore",
						cancellationToken).ConfigureAwait(false);

					snapshotRelativePaths.Add(relativeUnderData);
					restoredFiles.Add((destinationPath, manifestEntry.Sha256));
				}
			}

			var deletedOrphans = 0;
			var deletedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

			var currentSyncableFiles = HostExclusionPolicy.EnumerateSyncableFiles(targetDataDirectory);
			foreach (var existingFile in currentSyncableFiles)
			{
				cancellationToken.ThrowIfCancellationRequested();

				if (snapshotRelativePaths.Contains(existingFile.RelativePathUnderData))
				{
					continue;
				}

				var safePath = AtomicFileOperations.ResolveSyncableDestinationPath(
					targetDataDirectory,
					existingFile.RelativePathUnderData);
				await AtomicFileOperations.DeleteFileWithRetryAsync(safePath, cancellationToken).ConfigureAwait(false);
				deletedPaths.Add(existingFile.RelativePathUnderData);
				deletedOrphans++;
			}

			if (additionalOrphanRelativePaths is not null)
			{
				foreach (var rawOrphan in additionalOrphanRelativePaths)
				{
					cancellationToken.ThrowIfCancellationRequested();

					var normalizedOrphan = HostExclusionPolicy.NormalizeRelativePath(rawOrphan);
					if (!HostExclusionPolicy.IsSyncableDataRelativePath(normalizedOrphan)
						|| snapshotRelativePaths.Contains(normalizedOrphan)
						|| deletedPaths.Contains(normalizedOrphan))
					{
						continue;
					}

					var safePath = AtomicFileOperations.ResolveSyncableDestinationPath(
						targetDataDirectory,
						normalizedOrphan);
					if (File.Exists(safePath))
					{
						await AtomicFileOperations.DeleteFileWithRetryAsync(safePath, cancellationToken)
							.ConfigureAwait(false);
						deletedPaths.Add(normalizedOrphan);
						deletedOrphans++;
					}
				}
			}

			foreach (var (destinationPath, expectedSha256) in restoredFiles)
			{
				cancellationToken.ThrowIfCancellationRequested();

				var actualSha256 = await AtomicFileOperations.ComputeFileSha256Async(destinationPath, cancellationToken)
					.ConfigureAwait(false);
				if (!string.Equals(actualSha256, expectedSha256, StringComparison.OrdinalIgnoreCase))
				{
					throw new InvalidDataException(
						$"Post-restore verification failed for '{Path.GetFileName(destinationPath)}'.");
				}
			}

			return new SnapshotRestoreResult(
				manifest.SnapshotId,
				restoredFiles.Count,
				deletedOrphans,
				VerifiedZeroExclusions: true);
		}
		finally
		{
			_gate.Release();
		}
	}

	public void Dispose() => _gate.Dispose();

	private static async Task<IReadOnlyList<SnapshotManifestEntry>> WriteArchiveAsync(
		string archivePath,
		IReadOnlyList<SyncableFileEntry> files,
		CancellationToken cancellationToken)
	{
		var entries = new List<SnapshotManifestEntry>(files.Count);

		await using var archiveStream = new FileStream(
			archivePath,
			FileMode.CreateNew,
			FileAccess.ReadWrite,
			FileShare.None);

		using var archive = new ZipArchive(archiveStream, ZipArchiveMode.Create, leaveOpen: true);

		foreach (var file in files)
		{
			cancellationToken.ThrowIfCancellationRequested();

			var archiveEntryPath = $"data/{file.RelativePathUnderData}";
			if (HostExclusionPolicy.IsExcludedArchiveEntry(archiveEntryPath))
			{
				throw new SnapshotLeakDetectedException(
					$"Refused to write excluded path '{archiveEntryPath}' into pre-change snapshot.");
			}

			var zipEntry = archive.CreateEntry(archiveEntryPath, CompressionLevel.Fastest);
			await using var entryStream = zipEntry.Open();
			await using var sourceStream = new FileStream(
				file.FullPath,
				FileMode.Open,
				FileAccess.Read,
				FileShare.ReadWrite);

			using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
			var buffer = new byte[81920];
			long copiedBytes = 0;

			int bytesRead;
			while ((bytesRead = await sourceStream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
			{
				await entryStream.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken).ConfigureAwait(false);
				hasher.AppendData(buffer, 0, bytesRead);
				copiedBytes += bytesRead;
			}

			var digest = Convert.ToHexStringLower(hasher.GetHashAndReset());
			entries.Add(new SnapshotManifestEntry(archiveEntryPath, digest, copiedBytes));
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
		var protectedSnapshots = CollectProtectedSnapshotDirectories();
		var directories = Directory
			.EnumerateDirectories(snapshotRoot)
			.Where(static dir => !Path.GetFileName(dir).StartsWith(".staging-", StringComparison.Ordinal))
			.OrderByDescending(Path.GetFileName, StringComparer.Ordinal)
			.ToArray();

		for (var i = limit; i < directories.Length; i++)
		{
			var normalizedCandidate = NormalizeDirectoryPath(directories[i]);
			if (protectedSnapshots.Contains(normalizedCandidate))
			{
				continue;
			}

			TryDeleteDirectory(directories[i]);
		}
	}

	private HashSet<string> CollectProtectedSnapshotDirectories()
	{
		var comparer = OperatingSystem.IsLinux()
			? StringComparer.Ordinal
			: StringComparer.OrdinalIgnoreCase;
		var protectedDirectories = new HashSet<string>(comparer);

		var pluginDataDirectory = _pathResolver.TryResolvePluginDataDirectory();
		if (string.IsNullOrWhiteSpace(pluginDataDirectory))
		{
			return protectedDirectories;
		}

		var stagingRoot = _pathResolver.ResolveApplyStagingRootDirectory();
		if (!Directory.Exists(stagingRoot))
		{
			return protectedDirectories;
		}

		try
		{
			foreach (var stagingDir in Directory.EnumerateDirectories(stagingRoot))
			{
				var journalPath = Path.Combine(stagingDir, StagedApplyCoordinator.JournalFileName);
				if (!File.Exists(journalPath))
				{
					continue;
				}

				try
				{
					var journalJson = File.ReadAllText(journalPath);
					var journal = JsonSerializer.Deserialize<ApplyJournal>(journalJson, JsonOptions);
					if (journal is null
						|| journal.Status is StagedApplyCoordinator.StatusCommitted or StagedApplyCoordinator.StatusRolledBack
						|| string.IsNullOrWhiteSpace(journal.SnapshotDirectory))
					{
						continue;
					}

					protectedDirectories.Add(NormalizeDirectoryPath(journal.SnapshotDirectory));
				}
				catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
				{
				}
			}
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
		}

		return protectedDirectories;
	}

	private static string NormalizeDirectoryPath(string path) =>
		Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

	private static void TryDeleteDirectory(string path)
	{
		try
		{
			if (Directory.Exists(path))
			{
				Directory.Delete(path, recursive: true);
			}
		}
		catch (IOException)
		{
		}
		catch (UnauthorizedAccessException)
		{
		}
	}
}
