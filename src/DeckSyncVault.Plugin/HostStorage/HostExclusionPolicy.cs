using System.Text.RegularExpressions;

namespace DeckSyncVault.Plugin.HostStorage;

/// <summary>
/// Enforces INV-4 by restricting syncable entity paths strictly to official Macro Deck API entities
/// (<c>profiles/</c>, <c>automations/</c>, <c>scripts/</c>, <c>variables/</c>), excluding all
/// other plugins' data (<c>integration-data/</c>), secrets, credentials, and host internals, and scanning
/// text content for recognizable secret material.
/// </summary>
public static partial class HostExclusionPolicy
{
	private const int ScanChunkSize = 65_536;
	private const int ScanOverlapSize = 512;

	private static readonly StringComparer PathComparer = StringComparer.OrdinalIgnoreCase;

	/// <summary>
	/// Allowed canonical syncable prefixes captured and applied exclusively via <c>macrodeck-mcp/1</c>.
	/// Other plugins' <c>integration-data/</c> and internal host folders are strictly excluded.
	/// </summary>
	public static IReadOnlyList<string> SyncableDataPrefixes { get; } =
	[
		"profiles/",
		"automations/",
		"scripts/",
		"variables/",
	];

	private static readonly HashSet<string> ExcludedPathSegments = new(PathComparer)
	{
		"keys",
		"companion-app",
		"config",
		"logs",
		"backups",
		"integration-data",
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
	/// Returns <see langword="true"/> if a canonical relative entity path is allowed in syncable state and snapshots.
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

		return !ContainsExcludedSegmentOrFile(normalized);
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
	public static bool ContainsPotentialSecret(ReadOnlySpan<char> content) =>
		ContainsSensitiveContent(content);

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
	/// Streams a text stream in bounded overlapping chunks so arbitrarily large payloads are scanned for secret patterns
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

	private static bool ContainsExcludedSegmentOrFile(string normalizedPath)
	{
		var segments = normalizedPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
		if (segments.Length == 0)
		{
			return true;
		}

		for (var i = 0; i < segments.Length - 1; i++)
		{
			if (ExcludedPathSegments.Contains(segments[i]))
			{
				return true;
			}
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
