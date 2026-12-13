using System.Text.RegularExpressions;

namespace DeckSyncVault.Plugin.Backups;

/// <summary>
/// Configurable transport bounds for <see cref="GitHubBackupStoreProvider"/> (AD-4).
/// </summary>
public sealed class GitHubBackupOptions
{
	public const string HttpClientName = "GitHubBackup";

	/// <summary>
	/// Base URI for GitHub REST API v3. Defaults to <c>https://api.github.com/</c>.
	/// </summary>
	public Uri ApiBaseUri { get; set; } = new("https://api.github.com/");

	/// <summary>
	/// Maximum timeout for each GitHub REST API request.
	/// </summary>
	public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(30);

	/// <summary>
	/// Maximum encrypted envelope size accepted for upload or download (default 25 MiB).
	/// </summary>
	public long MaxEnvelopeBytes { get; set; } = 25L * 1024 * 1024;

	/// <summary>
	/// Maximum number of retries on transient HTTP 429/5xx or secondary rate-limit responses.
	/// </summary>
	public int MaxRetries { get; set; } = 3;

	/// <summary>
	/// Initial exponential backoff delay before the first retry. Can be set to <see cref="TimeSpan.Zero"/> in unit tests.
	/// </summary>
	public TimeSpan InitialRetryDelay { get; set; } = TimeSpan.FromMilliseconds(250);

	/// <summary>
	/// Upper cap applied to any server-supplied <c>Retry-After</c> header or exponential backoff delay.
	/// </summary>
	public TimeSpan MaxRetryDelay { get; set; } = TimeSpan.FromSeconds(10);
}

/// <summary>
/// Immutable snapshot of host-managed GitHub backup settings and secrets kept strictly in memory (AD-6, INV-4).
/// </summary>
public sealed record GitHubBackupConfigSnapshot(
	Guid EntryId,
	string Owner,
	string Repository,
	string Branch,
	string PathPrefix,
	string OriginHostId,
	string PersonalAccessToken,
	string OwnerRecoveryKey)
{
	public string FullRepositoryName => $"{Owner}/{Repository}";
}

/// <summary>
/// Thread-safe in-memory holder for GitHub backup configuration and validation helpers.
/// </summary>
public sealed partial class GitHubBackupCredentials
{
	public const string DefaultBranch = "main";
	public const string DefaultPathPrefix = "snapshots";

	private readonly Lock _lock = new();
	private GitHubBackupConfigSnapshot? _current;

	public GitHubBackupConfigSnapshot? Current
	{
		get
		{
			lock (_lock)
			{
				return _current;
			}
		}
	}

	public bool IsConfigured => Current is not null;

	public void Update(GitHubBackupConfigSnapshot snapshot)
	{
		ArgumentNullException.ThrowIfNull(snapshot);
		lock (_lock)
		{
			_current = snapshot;
		}
	}

	public void Clear()
	{
		lock (_lock)
		{
			_current = null;
		}
	}

	/// <summary>
	/// Parses and validates a GitHub repository identifier in <c>owner/repo</c> form.
	/// Rejects URLs, embedded credentials, path traversal, and invalid characters.
	/// </summary>
	public static bool TryParseOwnerRepository(string? raw, out string owner, out string repository)
	{
		owner = string.Empty;
		repository = string.Empty;

		if (string.IsNullOrWhiteSpace(raw))
		{
			return false;
		}

		var trimmed = raw.Trim();
		if (trimmed.Contains("://", StringComparison.Ordinal) || trimmed.Contains('@') || trimmed.Contains('\\'))
		{
			return false;
		}

		var parts = trimmed.Split('/');
		if (parts.Length != 2)
		{
			return false;
		}

		var candidateOwner = parts[0].Trim();
		var candidateRepo = parts[1].Trim();
		if (candidateRepo.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
		{
			candidateRepo = candidateRepo[..^4];
		}

		if (!OwnerSlugRegex().IsMatch(candidateOwner)
			|| !RepoSlugRegex().IsMatch(candidateRepo)
			|| candidateRepo is "." or ".."
			|| candidateRepo.Contains("..", StringComparison.Ordinal))
		{
			return false;
		}

		owner = candidateOwner;
		repository = candidateRepo;
		return true;
	}

	/// <summary>
	/// Validates and normalizes a Git branch name (defaulting to <c>main</c> when omitted).
	/// </summary>
	public static bool TryNormalizeBranch(string? raw, out string branch)
	{
		if (string.IsNullOrWhiteSpace(raw))
		{
			branch = DefaultBranch;
			return true;
		}

		var trimmed = raw.Trim();
		if (trimmed.Length > 128
			|| trimmed.StartsWith('/')
			|| trimmed.EndsWith('/')
			|| trimmed.StartsWith('.')
			|| trimmed.EndsWith('.')
			|| trimmed.Contains("..", StringComparison.Ordinal)
			|| trimmed.Contains("//", StringComparison.Ordinal)
			|| trimmed.Contains('\\')
			|| !BranchNameRegex().IsMatch(trimmed))
		{
			branch = string.Empty;
			return false;
		}

		branch = trimmed;
		return true;
	}

	/// <summary>
	/// Validates and normalizes a repository folder prefix for encrypted snapshot files.
	/// </summary>
	public static bool TryNormalizePathPrefix(string? raw, out string pathPrefix)
	{
		if (string.IsNullOrWhiteSpace(raw))
		{
			pathPrefix = DefaultPathPrefix;
			return true;
		}

		var normalized = raw.Trim().Replace('\\', '/').Trim('/');
		if (normalized.Length == 0 || normalized.Length > 128)
		{
			pathPrefix = string.Empty;
			return false;
		}

		var segments = normalized.Split('/');
		foreach (var segment in segments)
		{
			if (segment.Length == 0
				|| segment is "." or ".."
				|| !PathSegmentRegex().IsMatch(segment))
			{
				pathPrefix = string.Empty;
				return false;
			}
		}

		pathPrefix = string.Join('/', segments);
		return true;
	}

	/// <summary>
	/// Resolves and sanitizes the origin host identifier stored in unencrypted envelope metadata.
	/// </summary>
	public static string ResolveOriginHostId(string? raw)
	{
		var candidate = string.IsNullOrWhiteSpace(raw) ? Environment.MachineName : raw.Trim();
		if (string.IsNullOrWhiteSpace(candidate))
		{
			candidate = "macrodeck-host";
		}

		if (candidate.Length > 64)
		{
			candidate = candidate[..64];
		}

		return candidate;
	}

	[GeneratedRegex("^[A-Za-z0-9](?:[A-Za-z0-9-]{0,38})$", RegexOptions.CultureInvariant)]
	private static partial Regex OwnerSlugRegex();

	[GeneratedRegex("^[A-Za-z0-9._-]{1,100}$", RegexOptions.CultureInvariant)]
	private static partial Regex RepoSlugRegex();

	[GeneratedRegex("^[A-Za-z0-9._/-]+$", RegexOptions.CultureInvariant)]
	private static partial Regex BranchNameRegex();

	[GeneratedRegex("^[A-Za-z0-9._-]+$", RegexOptions.CultureInvariant)]
	private static partial Regex PathSegmentRegex();
}
