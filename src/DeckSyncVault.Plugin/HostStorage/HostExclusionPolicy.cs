using System.Text.RegularExpressions;

namespace DeckSyncVault.Plugin.HostStorage;

/// <summary>
/// Represents a single syncable file enumerated under Macro Deck's <c>data/</c> directory.
/// </summary>
public sealed record SyncableFileEntry(
	string FullPath,
	string RelativePathUnderData,
	long SizeBytes);

/// <summary>
/// Enforces INV-4 by excluding machine-local identity directories, credentials, logs, and secret tables.
/// </summary>
public static partial class HostExclusionPolicy
{
	private const int ScanChunkSize = 65_536;
	private const int ScanOverlapSize = 512;

	private static readonly StringComparer PathComparer = StringComparer.OrdinalIgnoreCase;

	/// <summary>
	/// Top-level host directories excluded from every sync payload and snapshot.
	/// </summary>
	public static IReadOnlySet<string> ExcludedHostRootDirectories { get; } = new HashSet<string>(PathComparer)
	{
		"keys",
		"companion-app",
		"config",
		"logs",
		"backups",
		"platform-tools",
		"plugins",
		"resources",
		"store",
	};

	/// <summary>
	/// Host database tables containing local credentials, devices, tokens, or registrations (INV-4).
	/// </summary>
	public static IReadOnlySet<string> ExcludedDatabaseTables { get; } = new HashSet<string>(PathComparer)
	{
		"app_user",
		"device",
		"secret",
		"refresh_token",
		"plugin_access_token",
		"mcp_access_token",
		"plugin_registration",
	};

	/// <summary>
	/// Allowed syncable prefixes relative to Macro Deck's <c>data/</c> directory.
	/// </summary>
	public static IReadOnlyList<string> SyncableDataPrefixes { get; } =
	[
		"profiles/",
		"automations/",
		"fonts/",
		"icons/packs/",
		"integration-data/",
		"scripts/",
	];

	private static readonly HashSet<string> ExcludedPathSegments = new(PathComparer)
	{
		"keys",
		"companion-app",
		"config",
		"logs",
		"backups",
		"secret-approvals",
		".git",
		".macrodeck-dev-state",
	};

	private static readonly HashSet<string> ExcludedFileNames = new(PathComparer)
	{
		"database.db",
		"database.db-wal",
		"database.db-shm",
		"restore.lock",
		"secrets.json",
		".DS_Store",
		"Thumbs.db",
	};

	private static readonly HashSet<string> ExcludedFileExtensions = new(PathComparer)
	{
		".key",
		".pem",
		".pfx",
		".p12",
		".crt",
		".cer",
		".lock",
		".tmp",
		".bak",
	};

	private static readonly HashSet<string> TextInspectableExtensions = new(PathComparer)
	{
		".json",
		".txt",
		".xml",
		".yaml",
		".yml",
		".config",
		".ps1",
		".psm1",
		".sh",
		".py",
		".bat",
		".cmd",
		".env",
		".ini",
		".toml",
		".conf",
		".cfg",
		".js",
		".ts",
		".cs",
	};

	/// <summary>
	/// Enumerates all syncable files under <paramref name="dataDirectory"/> in deterministic ordinal order,
	/// enforcing INV-4 exclusions and skipping symbolic links or reparse-point directories and files.
	/// </summary>
	public static IReadOnlyList<SyncableFileEntry> EnumerateSyncableFiles(string dataDirectory)
	{
		if (!Directory.Exists(dataDirectory))
		{
			throw new HostDataNotFoundException($"Macro Deck 'data' directory was not found at '{dataDirectory}'.");
		}

		var normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataDirectory));
		var rootInfo = new DirectoryInfo(normalizedRoot);
		if (IsReparseOrSymlink(rootInfo))
		{
			throw new HostDataNotFoundException($"Macro Deck 'data' directory at '{normalizedRoot}' is a reparse point.");
		}

		var results = new List<SyncableFileEntry>();
		var pendingDirectories = new Stack<DirectoryInfo>();
		pendingDirectories.Push(rootInfo);

		while (pendingDirectories.Count > 0)
		{
			var currentDirectory = pendingDirectories.Pop();

			foreach (var subDirectory in currentDirectory.EnumerateDirectories())
			{
				if (IsReparseOrSymlink(subDirectory) || !IsPathInsideRoot(subDirectory.FullName, normalizedRoot))
				{
					continue;
				}

				var relativeDir = NormalizeRelativePath(Path.GetRelativePath(normalizedRoot, subDirectory.FullName));
				if (HasExcludedDirectorySegment(relativeDir, isUnderDataPrefix: true))
				{
					continue;
				}

				pendingDirectories.Push(subDirectory);
			}

			foreach (var fileInfo in currentDirectory.EnumerateFiles())
			{
				if (IsReparseOrSymlink(fileInfo) || !IsPathInsideRoot(fileInfo.FullName, normalizedRoot))
				{
					continue;
				}

				var relativePath = NormalizeRelativePath(Path.GetRelativePath(normalizedRoot, fileInfo.FullName));
				if (!IsSyncableDataRelativePath(relativePath))
				{
					continue;
				}

				results.Add(new SyncableFileEntry(fileInfo.FullName, relativePath, fileInfo.Length));
			}
		}

		results.Sort(static (left, right) => string.CompareOrdinal(left.RelativePathUnderData, right.RelativePathUnderData));
		return results;
	}

	/// <summary>
	/// Returns <see langword="true"/> if a relative path under <c>data/</c> is allowed in syncable state and snapshots.
	/// </summary>
	public static bool IsSyncableDataRelativePath(string relativePathUnderData)
	{
		if (string.IsNullOrWhiteSpace(relativePathUnderData))
		{
			return false;
		}

		var normalized = NormalizeRelativePath(relativePathUnderData);
		if (HasUnsafePathSyntax(normalized))
		{
			return false;
		}

		var hasAllowedPrefix = false;
		foreach (var prefix in SyncableDataPrefixes)
		{
			if (normalized.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
			{
				hasAllowedPrefix = true;
				break;
			}
		}

		if (!hasAllowedPrefix)
		{
			return false;
		}

		return !ContainsExcludedSegmentOrFile(normalized, isUnderDataPrefix: true);
	}

	/// <summary>
	/// Returns <see langword="true"/> if an archive entry path violates INV-4 exclusion rules.
	/// </summary>
	public static bool IsExcludedArchiveEntry(string archiveEntryPath)
	{
		if (string.IsNullOrWhiteSpace(archiveEntryPath))
		{
			return true;
		}

		var normalized = NormalizeRelativePath(archiveEntryPath);
		if (HasUnsafePathSyntax(normalized))
		{
			return true;
		}

		if (normalized.StartsWith("data/", StringComparison.OrdinalIgnoreCase))
		{
			var underData = normalized["data/".Length..];
			return !IsSyncableDataRelativePath(underData);
		}

		return true;
	}

	/// <summary>
	/// Checks whether a file name or extension should be scanned for leaked secret patterns during verification.
	/// </summary>
	public static bool IsTextInspectableFile(string path)
	{
		var fileName = Path.GetFileName(path);
		if (fileName.StartsWith(".env", StringComparison.OrdinalIgnoreCase))
		{
			return true;
		}

		var extension = Path.GetExtension(fileName);
		return !string.IsNullOrEmpty(extension) && TextInspectableExtensions.Contains(extension);
	}

	/// <summary>
	/// Returns <see langword="true"/> when <paramref name="content"/> contains recognizable secret material such as
	/// PEM private keys, cloud access keys, or token literals.
	/// </summary>
	public static bool ContainsSensitiveContent(ReadOnlySpan<char> content)
	{
		if (content.IsEmpty)
		{
			return false;
		}

		return PrivateKeyRegex().IsMatch(content)
			|| GitHubTokenRegex().IsMatch(content)
			|| AwsAccessKeyRegex().IsMatch(content)
			|| GoogleApiKeyRegex().IsMatch(content)
			|| JwtRegex().IsMatch(content)
			|| UrlCredentialRegex().IsMatch(content)
			|| SecretAssignmentRegex().IsMatch(content);
	}

	/// <summary>
	/// Streams a text stream in bounded overlapping chunks so arbitrarily large files are scanned for secret patterns
	/// without unbounded memory allocation.
	/// </summary>
	public static async Task<bool> ContainsSensitiveContentAsync(
		Stream stream,
		CancellationToken cancellationToken = default)
	{
		using var reader = new StreamReader(stream, leaveOpen: true);
		var buffer = new char[ScanOverlapSize + ScanChunkSize];
		var carry = 0;

		while (true)
		{
			cancellationToken.ThrowIfCancellationRequested();

			var read = await reader.ReadAsync(buffer.AsMemory(carry, ScanChunkSize), cancellationToken)
				.ConfigureAwait(false);
			if (read == 0)
			{
				break;
			}

			var total = carry + read;
			if (ContainsSensitiveContent(buffer.AsSpan(0, total)))
			{
				return true;
			}

			if (total > ScanOverlapSize)
			{
				buffer.AsSpan(total - ScanOverlapSize, ScanOverlapSize).CopyTo(buffer);
				carry = ScanOverlapSize;
			}
			else
			{
				carry = total;
			}
		}

		return false;
	}

	internal static string NormalizeRelativePath(string path)
	{
		var normalized = path.Replace('\\', '/');
		while (normalized.StartsWith("./", StringComparison.Ordinal))
		{
			normalized = normalized[2..];
		}

		return normalized;
	}

	private static bool HasUnsafePathSyntax(string normalizedPath)
	{
		if (normalizedPath.StartsWith('/') || Path.IsPathRooted(normalizedPath))
		{
			return true;
		}

		var segments = normalizedPath.Split('/', StringSplitOptions.None);
		foreach (var segment in segments)
		{
			if (segment is "" or "." or "..")
			{
				return true;
			}
		}

		return false;
	}

	private static bool IsReparseOrSymlink(FileSystemInfo info) =>
		info.Attributes.HasFlag(FileAttributes.ReparsePoint) || info.LinkTarget is not null;

	private static bool IsPathInsideRoot(string candidatePath, string normalizedRoot)
	{
		var fullCandidate = Path.GetFullPath(candidatePath);
		return fullCandidate.StartsWith(normalizedRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
	}

	private static bool HasExcludedDirectorySegment(string normalizedDirectoryPath, bool isUnderDataPrefix)
	{
		var segments = normalizedDirectoryPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
		return HasExcludedDirectorySegment(segments, segments.Length, isUnderDataPrefix);
	}

	private static bool HasExcludedDirectorySegment(string[] segments, int directorySegmentCount, bool isUnderDataPrefix)
	{
		for (var i = 0; i < directorySegmentCount; i++)
		{
			if (ExcludedPathSegments.Contains(segments[i]))
			{
				return true;
			}

			if (isUnderDataPrefix &&
				i == 0 &&
				segments[0].Equals("icons", StringComparison.OrdinalIgnoreCase) &&
				directorySegmentCount > 1 &&
				segments[1].Equals("staging", StringComparison.OrdinalIgnoreCase))
			{
				return true;
			}
		}

		return false;
	}

	private static bool ContainsExcludedSegmentOrFile(string normalizedPath, bool isUnderDataPrefix)
	{
		var segments = normalizedPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
		if (segments.Length == 0)
		{
			return true;
		}

		if (HasExcludedDirectorySegment(segments, segments.Length - 1, isUnderDataPrefix))
		{
			return true;
		}

		var fileName = segments[^1];
		if (ExcludedFileNames.Contains(fileName))
		{
			return true;
		}

		var extension = Path.GetExtension(fileName);
		return !string.IsNullOrEmpty(extension) && ExcludedFileExtensions.Contains(extension);
	}

	[GeneratedRegex("-----BEGIN [A-Z ]*PRIVATE KEY-----", RegexOptions.CultureInvariant)]
	private static partial Regex PrivateKeyRegex();

	[GeneratedRegex(@"\b(gh[pousr]_[A-Za-z0-9]{30,}|github_pat_[A-Za-z0-9_]{40,})\b", RegexOptions.CultureInvariant)]
	private static partial Regex GitHubTokenRegex();

	[GeneratedRegex(@"\bAKIA[0-9A-Z]{16}\b", RegexOptions.CultureInvariant)]
	private static partial Regex AwsAccessKeyRegex();

	[GeneratedRegex(@"\bAIza[0-9A-Za-z_-]{35}\b", RegexOptions.CultureInvariant)]
	private static partial Regex GoogleApiKeyRegex();

	[GeneratedRegex(@"\beyJ[A-Za-z0-9_-]{10,}\.eyJ[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}\b", RegexOptions.CultureInvariant)]
	private static partial Regex JwtRegex();

	[GeneratedRegex(@"https?://[^/\s:@]+:[^/\s:@]{3,}@[^/\s]+", RegexOptions.CultureInvariant)]
	private static partial Regex UrlCredentialRegex();

	[GeneratedRegex(
		@"(?ix)\b(password|passwd|secret|api[_-]?key|access[_-]?token|client[_-]?secret|enrollment[_-]?token)\b[""']?\s*[:=]\s*[""'][^""'\s<>{}$%]{8,}[""']",
		RegexOptions.CultureInvariant)]
	private static partial Regex SecretAssignmentRegex();
}
