using System.Security.Cryptography;

namespace DeckSyncVault.Plugin.HostStorage;

/// <summary>
/// Provides same-volume atomic file replacement, path containment verification, and bounded lock-retry helpers
/// shared by staged apply and snapshot rollback (INV-3, INV-4).
/// </summary>
internal static class AtomicFileOperations
{
	private static readonly int[] RetryDelaysMs = [25, 50, 100, 200];
	private static readonly AsyncLocal<Action<string, int>?> RetryObserver = new();

	internal static IDisposable SetRetryObserverForTesting(Action<string, int> observer)
	{
		ArgumentNullException.ThrowIfNull(observer);
		var previous = RetryObserver.Value;
		RetryObserver.Value = observer;
		return new RetryObserverScope(previous);
	}

	private sealed class RetryObserverScope(Action<string, int>? previous) : IDisposable
	{
		public void Dispose() => RetryObserver.Value = previous;
	}

	public static string ResolveSyncableDestinationPath(string dataDirectory, string relativePathUnderData)
	{
		if (!HostExclusionPolicy.IsSyncableDataRelativePath(relativePathUnderData))
		{
			throw new UnsafeHostPathException(
				$"Path '{relativePathUnderData}' is excluded or outside Macro Deck's syncable 'data/' scope (INV-4).");
		}

		var normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataDirectory));
		var rootInfo = new DirectoryInfo(normalizedRoot);
		if (rootInfo.Exists && IsReparseOrSymlink(rootInfo))
		{
			throw new UnsafeHostPathException(
				$"Macro Deck 'data' directory at '{normalizedRoot}' is a reparse point.");
		}

		var normalizedRelative = HostExclusionPolicy.NormalizeRelativePath(relativePathUnderData);
		var combined = Path.GetFullPath(
			Path.Combine(normalizedRoot, normalizedRelative.Replace('/', Path.DirectorySeparatorChar)));

		var comparison = OperatingSystem.IsLinux()
			? StringComparison.Ordinal
			: StringComparison.OrdinalIgnoreCase;

		if (!combined.StartsWith(normalizedRoot + Path.DirectorySeparatorChar, comparison))
		{
			throw new UnsafeHostPathException(
				$"Path '{relativePathUnderData}' resolves outside Macro Deck's 'data/' directory (INV-4).");
		}

		EnsureNoSymlinkAncestorsInsideRoot(normalizedRoot, combined);
		return combined;
	}

	public static async Task WriteBytesAtomicallyAsync(
		string destinationPath,
		ReadOnlyMemory<byte> content,
		string tempTag,
		CancellationToken cancellationToken)
	{
		var directory = Path.GetDirectoryName(destinationPath)
			?? throw new InvalidOperationException($"Destination path '{destinationPath}' has no parent directory.");
		Directory.CreateDirectory(directory);

		var tempPath = Path.Combine(directory, $".dsv-{tempTag}-{Guid.NewGuid():N}.tmp");
		try
		{
			await using (var stream = new FileStream(
				tempPath,
				FileMode.CreateNew,
				FileAccess.Write,
				FileShare.None,
				bufferSize: 81920,
				FileOptions.Asynchronous | FileOptions.WriteThrough))
			{
				await stream.WriteAsync(content, cancellationToken).ConfigureAwait(false);
				await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
			}

			await ReplaceOrMoveWithRetryAsync(tempPath, destinationPath, cancellationToken).ConfigureAwait(false);
		}
		catch
		{
			TryDeleteFile(tempPath);
			throw;
		}
	}

	public static async Task<string> WriteStreamAtomicallyWithSha256Async(
		string destinationPath,
		Stream sourceStream,
		string? expectedSha256,
		string tempTag,
		CancellationToken cancellationToken)
	{
		var directory = Path.GetDirectoryName(destinationPath)
			?? throw new InvalidOperationException($"Destination path '{destinationPath}' has no parent directory.");
		Directory.CreateDirectory(directory);

		var tempPath = Path.Combine(directory, $".dsv-{tempTag}-{Guid.NewGuid():N}.tmp");
		try
		{
			string digest;
			await using (var targetStream = new FileStream(
				tempPath,
				FileMode.CreateNew,
				FileAccess.Write,
				FileShare.None,
				bufferSize: 81920,
				FileOptions.Asynchronous | FileOptions.WriteThrough))
			{
				using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
				var buffer = new byte[81920];
				int bytesRead;
				while ((bytesRead = await sourceStream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
				{
					await targetStream.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken).ConfigureAwait(false);
					hasher.AppendData(buffer, 0, bytesRead);
				}

				await targetStream.FlushAsync(cancellationToken).ConfigureAwait(false);
				digest = Convert.ToHexStringLower(hasher.GetHashAndReset());
			}

			if (!string.IsNullOrWhiteSpace(expectedSha256)
				&& !string.Equals(digest, expectedSha256, StringComparison.OrdinalIgnoreCase))
			{
				throw new InvalidDataException(
					$"SHA-256 mismatch while restoring '{Path.GetFileName(destinationPath)}': expected '{expectedSha256}', got '{digest}'.");
			}

			await ReplaceOrMoveWithRetryAsync(tempPath, destinationPath, cancellationToken).ConfigureAwait(false);
			return digest;
		}
		catch
		{
			TryDeleteFile(tempPath);
			throw;
		}
	}

	public static async Task<string> ComputeFileSha256Async(string filePath, CancellationToken cancellationToken)
	{
		await using var stream = new FileStream(
			filePath,
			FileMode.Open,
			FileAccess.Read,
			FileShare.ReadWrite,
			bufferSize: 81920,
			FileOptions.Asynchronous);

		var hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
		return Convert.ToHexStringLower(hash);
	}

	public static async Task ReplaceOrMoveWithRetryAsync(
		string tempSourcePath,
		string destinationPath,
		CancellationToken cancellationToken)
	{
		for (var attempt = 0; ; attempt++)
		{
			cancellationToken.ThrowIfCancellationRequested();

			try
			{
				if (File.Exists(destinationPath))
				{
					File.Replace(
						tempSourcePath,
						destinationPath,
						destinationBackupFileName: null,
						ignoreMetadataErrors: true);
				}
				else
				{
					File.Move(tempSourcePath, destinationPath, overwrite: true);
				}

				return;
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < RetryDelaysMs.Length)
			{
				RetryObserver.Value?.Invoke(destinationPath, attempt);
				await Task.Delay(RetryDelaysMs[attempt], cancellationToken).ConfigureAwait(false);
			}
		}
	}

	public static async Task DeleteFileWithRetryAsync(string filePath, CancellationToken cancellationToken)
	{
		if (!File.Exists(filePath))
		{
			return;
		}

		for (var attempt = 0; ; attempt++)
		{
			cancellationToken.ThrowIfCancellationRequested();

			try
			{
				if (File.Exists(filePath))
				{
					File.Delete(filePath);
				}

				return;
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < RetryDelaysMs.Length)
			{
				RetryObserver.Value?.Invoke(filePath, attempt);
				await Task.Delay(RetryDelaysMs[attempt], cancellationToken).ConfigureAwait(false);
			}
		}
	}

	public static void TryDeleteFile(string path)
	{
		try
		{
			if (File.Exists(path))
			{
				File.Delete(path);
			}
		}
		catch (IOException)
		{
		}
		catch (UnauthorizedAccessException)
		{
		}
	}

	public static void TryDeleteDirectory(string path)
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

	public static void CleanupTempFiles(string rootDirectory, string searchPattern)
	{
		if (!Directory.Exists(rootDirectory))
		{
			return;
		}

		try
		{
			foreach (var tempFile in Directory.EnumerateFiles(rootDirectory, searchPattern, SearchOption.AllDirectories))
			{
				TryDeleteFile(tempFile);
			}
		}
		catch (IOException)
		{
		}
		catch (UnauthorizedAccessException)
		{
		}
	}

	private static void EnsureNoSymlinkAncestorsInsideRoot(string normalizedRoot, string fullDestinationPath)
	{
		var current = Path.GetDirectoryName(fullDestinationPath);
		var comparison = OperatingSystem.IsLinux()
			? StringComparison.Ordinal
			: StringComparison.OrdinalIgnoreCase;

		while (!string.IsNullOrEmpty(current)
			&& current.Length > normalizedRoot.Length
			&& current.StartsWith(normalizedRoot, comparison))
		{
			var dirInfo = new DirectoryInfo(current);
			if (dirInfo.Exists && IsReparseOrSymlink(dirInfo))
			{
				throw new UnsafeHostPathException(
					$"Target directory '{current}' is a reparse point and cannot be written safely.");
			}

			current = Path.GetDirectoryName(current);
		}

		var fileInfo = new FileInfo(fullDestinationPath);
		if (fileInfo.Exists && IsReparseOrSymlink(fileInfo))
		{
			throw new UnsafeHostPathException(
				$"Target file '{fullDestinationPath}' is a reparse point and cannot be written safely.");
		}
	}

	private static bool IsReparseOrSymlink(FileSystemInfo info) =>
		info.Attributes.HasFlag(FileAttributes.ReparsePoint) || info.LinkTarget is not null;
}
