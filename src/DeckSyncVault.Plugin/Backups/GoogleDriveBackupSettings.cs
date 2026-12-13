using System.Security.Cryptography;
using System.Text;

namespace DeckSyncVault.Plugin.Backups;

/// <summary>
/// Configurable OAuth 2.0 and Google Drive REST API v3 transport bounds (AD-4, AD-6).
/// Contains zero embedded OAuth client secrets; the owner supplies client credentials via host config flow.
/// </summary>
public sealed class GoogleDriveBackupOptions
{
	public const string HttpClientName = "GoogleDriveBackup";
	public const string DriveFileScope = "https://www.googleapis.com/auth/drive.file";

	public Uri AuthorizeEndpoint { get; set; } = new("https://accounts.google.com/o/oauth2/v2/auth");

	public Uri TokenEndpoint { get; set; } = new("https://oauth2.googleapis.com/token");

	public Uri DriveApiBaseUri { get; set; } = new("https://www.googleapis.com/drive/v3/");

	public Uri DriveUploadBaseUri { get; set; } = new("https://www.googleapis.com/upload/drive/v3/");

	public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(30);

	public long MaxEnvelopeBytes { get; set; } = 25L * 1024 * 1024;

	public int MaxRetries { get; set; } = 3;

	public TimeSpan InitialRetryDelay { get; set; } = TimeSpan.FromMilliseconds(250);

	public TimeSpan MaxRetryDelay { get; set; } = TimeSpan.FromSeconds(10);

	public TimeSpan TokenRefreshSkew { get; set; } = TimeSpan.FromMinutes(2);
}

/// <summary>
/// Immutable snapshot of host-managed Google Drive OAuth credentials and backup settings kept strictly in memory (AD-6, INV-4).
/// </summary>
public sealed record GoogleDriveBackupConfigSnapshot(
	Guid EntryId,
	string ClientId,
	string? ClientSecret,
	string AccessToken,
	string RefreshToken,
	DateTimeOffset AccessTokenExpiresAtUtc,
	string FolderName,
	string OriginHostId,
	string OwnerRecoveryKey);

/// <summary>
/// Callback used to persist rotated OAuth tokens back to Macro Deck's encrypted host secret storage.
/// </summary>
public delegate Task PersistGoogleDriveTokensAsync(
	Guid entryId,
	string accessToken,
	string? refreshToken,
	DateTimeOffset expiresAtUtc,
	CancellationToken cancellationToken);

/// <summary>
/// Thread-safe in-memory holder for Google Drive OAuth credentials, PKCE helpers, and validation utilities.
/// </summary>
public sealed class GoogleDriveBackupCredentials
{
	public const string DefaultFolderName = "Deck Sync Vault Backups";

	private readonly Lock _lock = new();
	private GoogleDriveBackupConfigSnapshot? _current;
	private PersistGoogleDriveTokensAsync? _persistTokensAsync;

	public GoogleDriveBackupConfigSnapshot? Current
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

	public void AttachTokenPersistence(PersistGoogleDriveTokensAsync? callback)
	{
		lock (_lock)
		{
			_persistTokensAsync = callback;
		}
	}

	public void Update(GoogleDriveBackupConfigSnapshot snapshot)
	{
		ArgumentNullException.ThrowIfNull(snapshot);
		lock (_lock)
		{
			_current = snapshot;
		}
	}

	public async Task UpdateRotatedTokensAsync(
		string accessToken,
		string? refreshToken,
		DateTimeOffset expiresAtUtc,
		CancellationToken cancellationToken = default)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);

		Guid entryId;
		PersistGoogleDriveTokensAsync? persistCallback;
		lock (_lock)
		{
			if (_current is null)
			{
				return;
			}

			var effectiveRefresh = string.IsNullOrWhiteSpace(refreshToken)
				? _current.RefreshToken
				: refreshToken.Trim();

			_current = _current with
			{
				AccessToken = accessToken.Trim(),
				RefreshToken = effectiveRefresh,
				AccessTokenExpiresAtUtc = expiresAtUtc.ToUniversalTime(),
			};

			entryId = _current.EntryId;
			persistCallback = _persistTokensAsync;
		}

		if (persistCallback is not null && entryId != Guid.Empty)
		{
			await persistCallback(entryId, accessToken.Trim(), refreshToken, expiresAtUtc.ToUniversalTime(), cancellationToken)
				.ConfigureAwait(false);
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
	/// Generates a cryptographically random RFC 7636 PKCE <c>code_verifier</c> (43 URL-safe characters).
	/// Must stay strictly in memory and never be persisted or logged.
	/// </summary>
	public static string GeneratePkceCodeVerifier()
	{
		Span<byte> randomBytes = stackalloc byte[32];
		RandomNumberGenerator.Fill(randomBytes);
		return Base64UrlEncode(randomBytes);
	}

	/// <summary>
	/// Computes the RFC 7636 S256 <c>code_challenge</c> for <paramref name="codeVerifier"/>.
	/// </summary>
	public static string ComputePkceS256Challenge(string codeVerifier)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(codeVerifier);
		var verifierBytes = Encoding.ASCII.GetBytes(codeVerifier);
		Span<byte> hash = stackalloc byte[32];
		SHA256.HashData(verifierBytes, hash);
		return Base64UrlEncode(hash);
	}

	public static bool TryValidateClientId(string? raw, out string clientId)
	{
		if (string.IsNullOrWhiteSpace(raw))
		{
			clientId = string.Empty;
			return false;
		}

		var trimmed = raw.Trim();
		if (trimmed.Length < 10 || trimmed.Length > 256 || trimmed.Any(char.IsWhiteSpace))
		{
			clientId = string.Empty;
			return false;
		}

		clientId = trimmed;
		return true;
	}

	public static bool TryNormalizeFolderName(string? raw, out string folderName)
	{
		if (string.IsNullOrWhiteSpace(raw))
		{
			folderName = DefaultFolderName;
			return true;
		}

		var trimmed = raw.Trim();
		if (trimmed.Length == 0 || trimmed.Length > 100 || trimmed.Contains('/') || trimmed.Contains('\\') || trimmed.Contains('\''))
		{
			folderName = string.Empty;
			return false;
		}

		folderName = trimmed;
		return true;
	}

	private static string Base64UrlEncode(ReadOnlySpan<byte> bytes) =>
		Convert.ToBase64String(bytes)
			.TrimEnd('=')
			.Replace('+', '-')
			.Replace('/', '_');
}
