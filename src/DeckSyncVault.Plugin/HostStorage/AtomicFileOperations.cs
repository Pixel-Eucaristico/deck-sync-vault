using System.Security.Cryptography;

namespace DeckSyncVault.Plugin.HostStorage;

/// <summary>
/// Provides same-volume atomic file replacement and bounded lock-retry helpers for Deck Sync Vault's
/// own plugin-private storage (<c>snapshots/</c>, <c>lan-sync/</c>, <c>lan-identity/</c>, <c>audit/</c>).
/// </summary>
internal static class AtomicFileOperations
{
	private static readonly int[] RetryDelaysMs = [25, 50, 100, 200];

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
}
