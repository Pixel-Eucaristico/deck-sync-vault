using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using DeckSyncVault.Plugin.HostStorage;
using DeckSyncVault.Plugin.Snapshots;
using Microsoft.Extensions.Options;
using Serilog;

namespace DeckSyncVault.Plugin.Backups;

/// <summary>
/// OAuth 2.0 token response returned by Google's token endpoint during PKCE code exchange or refresh.
/// </summary>
public sealed record GoogleOAuthTokenResult(
	string AccessToken,
	string? RefreshToken,
	DateTimeOffset ExpiresAtUtc);

/// <summary>
/// Off-machine encrypted snapshot store backed by Google Drive REST API v3 over .NET BCL
/// <see cref="IHttpClientFactory"/> using owner-supplied OAuth 2.0 + S256 PKCE credentials (E03-REQ-01..05, AD-4, AD-6).
/// </summary>
public sealed class GoogleDriveBackupStoreProvider : IBackupStoreProvider, IDisposable
{
	public const string GoogleDriveProviderId = "google-drive";
	public const string SnapshotFileSuffix = ".dsv.json";
	private const string DefaultUserAgent = "DeckSyncVault-MacroDeck-Plugin/1.0";
	private const string FolderMimeType = "application/vnd.google-apps.folder";

	private static readonly JsonSerializerOptions JsonOptions = new()
	{
		PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
		PropertyNameCaseInsensitive = true,
		DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
	};

	private readonly IHttpClientFactory _httpClientFactory;
	private readonly GoogleDriveBackupCredentials _credentials;
	private readonly GoogleDriveBackupOptions _options;
	private readonly TimeProvider _timeProvider;
	private readonly ILogger _logger;
	private readonly SemaphoreSlim _refreshLock = new(1, 1);

	public GoogleDriveBackupStoreProvider(
		IHttpClientFactory httpClientFactory,
		GoogleDriveBackupCredentials credentials,
		IOptions<GoogleDriveBackupOptions> options,
		TimeProvider timeProvider,
		ILogger logger)
	{
		_httpClientFactory = httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory));
		_credentials = credentials ?? throw new ArgumentNullException(nameof(credentials));
		_options = options?.Value ?? throw new ArgumentNullException(nameof(options));
		_timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
		_logger = (logger ?? throw new ArgumentNullException(nameof(logger))).ForContext<GoogleDriveBackupStoreProvider>();
	}

	public string ProviderId => GoogleDriveProviderId;

	/// <summary>
	/// Builds the Google OAuth 2.0 authorization URL with S256 PKCE challenge and least-privilege <c>drive.file</c> scope.
	/// </summary>
	public string BuildAuthorizationUrl(
		string clientId,
		string redirectUri,
		string state,
		string codeChallenge)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
		ArgumentException.ThrowIfNullOrWhiteSpace(redirectUri);
		ArgumentException.ThrowIfNullOrWhiteSpace(state);
		ArgumentException.ThrowIfNullOrWhiteSpace(codeChallenge);

		var baseUrl = _options.AuthorizeEndpoint.AbsoluteUri;
		var separator = baseUrl.Contains('?', StringComparison.Ordinal) ? "&" : "?";
		return $"{baseUrl}{separator}"
			+ $"client_id={Uri.EscapeDataString(clientId)}"
			+ $"&redirect_uri={Uri.EscapeDataString(redirectUri)}"
			+ $"&response_type=code"
			+ $"&scope={Uri.EscapeDataString(GoogleDriveBackupOptions.DriveFileScope)}"
			+ $"&access_type=offline"
			+ $"&prompt=consent"
			+ $"&state={Uri.EscapeDataString(state)}"
			+ $"&code_challenge={Uri.EscapeDataString(codeChallenge)}"
			+ $"&code_challenge_method=S256";
	}

	/// <summary>
	/// Exchanges an OAuth 2.0 authorization code and PKCE <paramref name="codeVerifier"/> for access and refresh tokens.
	/// Uses only owner-supplied credentials and never logs token or verifier values (AD-6, INV-4).
	/// </summary>
	public async Task<GoogleOAuthTokenResult> ExchangeAuthorizationCodeAsync(
		string clientId,
		string? clientSecret,
		string authorizationCode,
		string codeVerifier,
		string redirectUri,
		string? userAgent = null,
		CancellationToken cancellationToken = default)
	{
		var formFields = new List<KeyValuePair<string, string>>
		{
			new("grant_type", "authorization_code"),
			new("code", authorizationCode),
			new("client_id", clientId),
			new("code_verifier", codeVerifier),
			new("redirect_uri", redirectUri),
		};

		if (!string.IsNullOrWhiteSpace(clientSecret))
		{
			formFields.Add(new("client_secret", clientSecret.Trim()));
		}

		return await SendTokenRequestAsync(formFields, userAgent, cancellationToken).ConfigureAwait(false);
	}

	/// <summary>
	/// Verifies Google Drive reachability and OAuth token validity (refreshing automatically when expired).
	/// </summary>
	public async Task<BackupConnectionStatus> ValidateConnectionAsync(CancellationToken cancellationToken = default)
	{
		if (!_credentials.IsConfigured)
		{
			return new BackupConnectionStatus(
				IsReachable: false,
				IsPrivate: false,
				ProviderId,
				Summary: "Google Drive backup is not configured.",
				ErrorCode: "not-configured");
		}

		try
		{
			using var response = await SendAuthorizedDriveRequestAsync(
					token => CreateDriveGetRequest("files?pageSize=1&fields=files(id)", token),
					cancellationToken)
				.ConfigureAwait(false);

			var body = await ReadBoundedBodyAsync(response, cancellationToken).ConfigureAwait(false);
			EnsureDriveSuccessOrThrow(response, body, "validate connection");

			return new BackupConnectionStatus(
				IsReachable: true,
				IsPrivate: true,
				ProviderId,
				Summary: "Connected to Google Drive with least-privilege drive.file access.");
		}
		catch (BackupStoreException ex)
		{
			return new BackupConnectionStatus(
				IsReachable: false,
				IsPrivate: false,
				ProviderId,
				Summary: ex.Message,
				ErrorCode: ex.ErrorCode);
		}
	}

	/// <summary>
	/// Uploads a sealed encrypted snapshot envelope into the configured Google Drive backup folder using multipart REST v3.
	/// </summary>
	public async Task<BackupUploadResult> UploadSnapshotAsync(
		EncryptedSnapshotEnvelope envelope,
		ReadOnlyMemory<byte> serializedEnvelopeBytes,
		CancellationToken cancellationToken = default)
	{
		ArgumentNullException.ThrowIfNull(envelope);

		var config = RequireConfigured();
		if (serializedEnvelopeBytes.IsEmpty)
		{
			throw new BackupStoreException(ProviderId, "empty-payload", "Encrypted snapshot payload is empty.");
		}

		if (serializedEnvelopeBytes.Length > _options.MaxEnvelopeBytes)
		{
			throw new BackupStoreException(
				ProviderId,
				"payload-too-large",
				$"Encrypted snapshot payload ({serializedEnvelopeBytes.Length} bytes) exceeds limit of {_options.MaxEnvelopeBytes} bytes.");
		}

		EnsureEnvelopeContainsNoCredentials(serializedEnvelopeBytes.Span, config);

		var folderId = await EnsureBackupFolderAsync(config.FolderName, cancellationToken).ConfigureAwait(false);
		var fileName = $"{envelope.SnapshotId}{SnapshotFileSuffix}";

		var metadata = new DriveCreateFileMetadata(
			Name: fileName,
			MimeType: "application/json",
			Parents: [folderId],
			AppProperties: new Dictionary<string, string>(StringComparer.Ordinal)
			{
				["dsv_snapshot_id"] = envelope.SnapshotId,
				["dsv_created_utc"] = envelope.CreatedUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
				["dsv_origin_host"] = envelope.OriginHostId,
				["dsv_schema_version"] = envelope.HostSchemaVersion,
				["dsv_item_count"] = envelope.ItemCount.ToString(CultureInfo.InvariantCulture),
				["dsv_uncompressed_bytes"] = envelope.TotalUncompressedBytes.ToString(CultureInfo.InvariantCulture),
				["dsv_payload_sha256"] = envelope.PayloadSha256,
			});

		var metadataJson = JsonSerializer.SerializeToUtf8Bytes(metadata, JsonOptions);
		var boundary = $"dsv-boundary-{Guid.NewGuid():N}";
		var multipartBytes = BuildMultipartRelatedPayload(boundary, metadataJson, serializedEnvelopeBytes.Span);

		using var response = await SendAuthorizedDriveRequestAsync(
				token => CreateUploadMultipartRequest(
					"files?uploadType=multipart&fields=id,name,size,appProperties",
					token,
					boundary,
					multipartBytes),
				cancellationToken)
			.ConfigureAwait(false);

		var responseBytes = await ReadBoundedBodyAsync(response, cancellationToken).ConfigureAwait(false);
		EnsureDriveSuccessOrThrow(response, responseBytes, "upload snapshot");

		var created = JsonSerializer.Deserialize<DriveFileDto>(responseBytes, JsonOptions);
		if (created is null || string.IsNullOrWhiteSpace(created.Id))
		{
			throw new BackupStoreException(ProviderId, "invalid-response", "Google Drive upload did not return a file ID.");
		}

		var uploadedAtUtc = _timeProvider.GetUtcNow().ToUniversalTime();
		var descriptor = new BackupSnapshotDescriptor(
			envelope.SnapshotId,
			ProviderId,
			created.Id,
			envelope.CreatedUtc.ToUniversalTime(),
			envelope.OriginHostId,
			envelope.HostSchemaVersion,
			envelope.ItemCount,
			envelope.TotalUncompressedBytes,
			serializedEnvelopeBytes.Length,
			envelope.PayloadSha256);

		_logger.Information(
			"Uploaded encrypted snapshot {SnapshotId} ({Bytes} bytes) to Google Drive folder {FolderName}.",
			envelope.SnapshotId,
			serializedEnvelopeBytes.Length,
			config.FolderName);

		return new BackupUploadResult(descriptor, uploadedAtUtc, RemoteRevision: created.Id);
	}

	/// <summary>
	/// Lists encrypted snapshots stored in the Google Drive backup folder, ordered newest-first by UTC creation time.
	/// </summary>
	public async Task<IReadOnlyList<BackupSnapshotDescriptor>> ListSnapshotsAsync(CancellationToken cancellationToken = default)
	{
		var config = RequireConfigured();
		var folderId = await FindBackupFolderIdAsync(config.FolderName, cancellationToken).ConfigureAwait(false);
		if (folderId is null)
		{
			return [];
		}

		var query = $"'{folderId}' in parents and trashed = false and name contains '{SnapshotFileSuffix}'";
		var endpoint = $"files?q={Uri.EscapeDataString(query)}&fields={Uri.EscapeDataString("files(id,name,size,appProperties)")}&orderBy={Uri.EscapeDataString("createdTime desc")}&pageSize=100";

		using var response = await SendAuthorizedDriveRequestAsync(
				token => CreateDriveGetRequest(endpoint, token),
				cancellationToken)
			.ConfigureAwait(false);

		var responseBytes = await ReadBoundedBodyAsync(response, cancellationToken).ConfigureAwait(false);
		EnsureDriveSuccessOrThrow(response, responseBytes, "list snapshots");

		var list = JsonSerializer.Deserialize<DriveFileListResponse>(responseBytes, JsonOptions);
		if (list?.Files is null || list.Files.Length == 0)
		{
			return [];
		}

		var descriptors = new List<BackupSnapshotDescriptor>(list.Files.Length);
		foreach (var file in list.Files)
		{
			cancellationToken.ThrowIfCancellationRequested();

			if (string.IsNullOrWhiteSpace(file.Id)
				|| string.IsNullOrWhiteSpace(file.Name)
				|| !file.Name.EndsWith(SnapshotFileSuffix, StringComparison.OrdinalIgnoreCase))
			{
				continue;
			}

			if (TryBuildDescriptorFromAppProperties(file, out var descriptor))
			{
				descriptors.Add(descriptor!);
			}
			else
			{
				var rawBytes = await DownloadFileBytesAsync(file.Id, cancellationToken).ConfigureAwait(false);
				var envelope = SnapshotEnvelopeCipher.DeserializeEnvelope(rawBytes.Span);
				descriptors.Add(new BackupSnapshotDescriptor(
					envelope.SnapshotId,
					ProviderId,
					file.Id,
					envelope.CreatedUtc.ToUniversalTime(),
					envelope.OriginHostId,
					envelope.HostSchemaVersion,
					envelope.ItemCount,
					envelope.TotalUncompressedBytes,
					rawBytes.Length,
					envelope.PayloadSha256));
			}
		}

		descriptors.Sort(static (left, right) => right.CreatedUtc.CompareTo(left.CreatedUtc));
		return descriptors;
	}

	/// <summary>
	/// Downloads raw serialized <see cref="EncryptedSnapshotEnvelope"/> bytes from Google Drive for <paramref name="descriptor"/>.
	/// </summary>
	public Task<ReadOnlyMemory<byte>> DownloadSnapshotAsync(
		BackupSnapshotDescriptor descriptor,
		CancellationToken cancellationToken = default)
	{
		ArgumentNullException.ThrowIfNull(descriptor);
		_ = RequireConfigured();
		return DownloadFileBytesAsync(descriptor.RemoteLocator, cancellationToken);
	}

	private async Task<ReadOnlyMemory<byte>> DownloadFileBytesAsync(string fileId, CancellationToken cancellationToken)
	{
		var endpoint = $"files/{Uri.EscapeDataString(fileId)}?alt=media";
		using var response = await SendAuthorizedDriveRequestAsync(
				token => CreateDriveGetRequest(endpoint, token),
				cancellationToken)
			.ConfigureAwait(false);

		var bytes = await ReadBoundedBodyAsync(response, cancellationToken).ConfigureAwait(false);
		EnsureDriveSuccessOrThrow(response, bytes, "download snapshot");

		if (bytes.Length == 0)
		{
			throw new BackupStoreException(ProviderId, "empty-remote-content", "Downloaded Google Drive snapshot was empty.");
		}

		if (bytes.Length > _options.MaxEnvelopeBytes)
		{
			throw new BackupStoreException(
				ProviderId,
				"payload-too-large",
				$"Downloaded Google Drive snapshot exceeds maximum limit of {_options.MaxEnvelopeBytes} bytes.");
		}

		return bytes;
	}

	private async Task<string?> FindBackupFolderIdAsync(string folderName, CancellationToken cancellationToken)
	{
		var query = $"mimeType = '{FolderMimeType}' and name = '{folderName}' and trashed = false";
		var endpoint = $"files?q={Uri.EscapeDataString(query)}&fields={Uri.EscapeDataString("files(id,name)")}&pageSize=1";

		using var response = await SendAuthorizedDriveRequestAsync(
				token => CreateDriveGetRequest(endpoint, token),
				cancellationToken)
			.ConfigureAwait(false);

		var bytes = await ReadBoundedBodyAsync(response, cancellationToken).ConfigureAwait(false);
		EnsureDriveSuccessOrThrow(response, bytes, "locate backup folder");

		var list = JsonSerializer.Deserialize<DriveFileListResponse>(bytes, JsonOptions);
		return list?.Files is { Length: > 0 } ? list.Files[0].Id : null;
	}

	private async Task<string> EnsureBackupFolderAsync(string folderName, CancellationToken cancellationToken)
	{
		var existingId = await FindBackupFolderIdAsync(folderName, cancellationToken).ConfigureAwait(false);
		if (!string.IsNullOrWhiteSpace(existingId))
		{
			return existingId;
		}

		var body = JsonSerializer.SerializeToUtf8Bytes(
			new DriveCreateFileMetadata(folderName, FolderMimeType, Parents: null, AppProperties: null),
			JsonOptions);

		using var response = await SendAuthorizedDriveRequestAsync(
				token => CreateDriveJsonPostRequest("files?fields=id", token, body),
				cancellationToken)
			.ConfigureAwait(false);

		var bytes = await ReadBoundedBodyAsync(response, cancellationToken).ConfigureAwait(false);
		EnsureDriveSuccessOrThrow(response, bytes, "create backup folder");

		var created = JsonSerializer.Deserialize<DriveFileDto>(bytes, JsonOptions);
		if (created is null || string.IsNullOrWhiteSpace(created.Id))
		{
			throw new BackupStoreException(ProviderId, "invalid-response", "Google Drive did not return a folder ID.");
		}

		return created.Id;
	}

	private async Task<HttpResponseMessage> SendAuthorizedDriveRequestAsync(
		Func<string, HttpRequestMessage> requestFactory,
		CancellationToken cancellationToken)
	{
		var accessToken = await EnsureValidAccessTokenAsync(forceRefresh: false, cancellationToken).ConfigureAwait(false);
		var response = await SendWithRetryAsync(() => requestFactory(accessToken), cancellationToken).ConfigureAwait(false);

		if (response.StatusCode == HttpStatusCode.Unauthorized)
		{
			response.Dispose();
			accessToken = await EnsureValidAccessTokenAsync(forceRefresh: true, cancellationToken).ConfigureAwait(false);
			response = await SendWithRetryAsync(() => requestFactory(accessToken), cancellationToken).ConfigureAwait(false);
		}

		return response;
	}

	private async Task<string> EnsureValidAccessTokenAsync(bool forceRefresh, CancellationToken cancellationToken)
	{
		var config = RequireConfigured();
		var now = _timeProvider.GetUtcNow().ToUniversalTime();
		if (!forceRefresh && !string.IsNullOrWhiteSpace(config.AccessToken) && config.AccessTokenExpiresAtUtc > now + _options.TokenRefreshSkew)
		{
			return config.AccessToken;
		}

		await _refreshLock.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			config = RequireConfigured();
			now = _timeProvider.GetUtcNow().ToUniversalTime();
			if (!forceRefresh && !string.IsNullOrWhiteSpace(config.AccessToken) && config.AccessTokenExpiresAtUtc > now + _options.TokenRefreshSkew)
			{
				return config.AccessToken;
			}

			if (string.IsNullOrWhiteSpace(config.RefreshToken))
			{
				throw new BackupStoreException(
					ProviderId,
					"reauth-required",
					"Google Drive access token expired and no refresh token is available. Re-authorize Google Drive backup.");
			}

			var formFields = new List<KeyValuePair<string, string>>
			{
				new("grant_type", "refresh_token"),
				new("refresh_token", config.RefreshToken),
				new("client_id", config.ClientId),
			};

			if (!string.IsNullOrWhiteSpace(config.ClientSecret))
			{
				formFields.Add(new("client_secret", config.ClientSecret));
			}

			var refreshed = await SendTokenRequestAsync(formFields, userAgent: null, cancellationToken).ConfigureAwait(false);
			await _credentials
				.UpdateRotatedTokensAsync(refreshed.AccessToken, refreshed.RefreshToken, refreshed.ExpiresAtUtc, cancellationToken)
				.ConfigureAwait(false);

			_logger.Information("Refreshed Google Drive OAuth access token cleanly.");
			return refreshed.AccessToken;
		}
		finally
		{
			_refreshLock.Release();
		}
	}

	private async Task<GoogleOAuthTokenResult> SendTokenRequestAsync(
		IReadOnlyList<KeyValuePair<string, string>> formFields,
		string? userAgent,
		CancellationToken cancellationToken)
	{
		using var response = await SendWithRetryAsync(
				() =>
				{
					var req = new HttpRequestMessage(HttpMethod.Post, _options.TokenEndpoint)
					{
						Content = new FormUrlEncodedContent(formFields),
					};
					req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
					req.Headers.UserAgent.ParseAdd(string.IsNullOrWhiteSpace(userAgent) ? DefaultUserAgent : userAgent.Trim());
					return req;
				},
				cancellationToken)
			.ConfigureAwait(false);

		var bodyBytes = await ReadBoundedBodyAsync(response, cancellationToken).ConfigureAwait(false);
		if (!response.IsSuccessStatusCode)
		{
			var oauthError = TryReadOAuthErrorCode(bodyBytes);
			if (string.Equals(oauthError, "invalid_grant", StringComparison.OrdinalIgnoreCase))
			{
				throw new BackupStoreException(
					ProviderId,
					"reauth-required",
					"Google OAuth authorization expired or was revoked. Re-run the Google Drive setup flow.");
			}

			throw new BackupStoreException(
				ProviderId,
				"oauth-token-failed",
				$"Google OAuth token request failed (HTTP {(int)response.StatusCode}, error: {oauthError ?? "unknown"}).");
		}

		var tokenDto = JsonSerializer.Deserialize<GoogleTokenEndpointResponse>(bodyBytes, JsonOptions);
		if (tokenDto is null || string.IsNullOrWhiteSpace(tokenDto.AccessToken))
		{
			throw new BackupStoreException(ProviderId, "oauth-token-failed", "Google OAuth token response did not include an access token.");
		}

		var expiresIn = tokenDto.ExpiresIn > 0 ? tokenDto.ExpiresIn : 3600;
		var expiresAtUtc = _timeProvider.GetUtcNow().ToUniversalTime().AddSeconds(expiresIn);
		return new GoogleOAuthTokenResult(tokenDto.AccessToken, tokenDto.RefreshToken, expiresAtUtc);
	}

	private async Task<HttpResponseMessage> SendWithRetryAsync(
		Func<HttpRequestMessage> requestFactory,
		CancellationToken cancellationToken)
	{
		var client = _httpClientFactory.CreateClient(GoogleDriveBackupOptions.HttpClientName);

		for (var attempt = 0; ; attempt++)
		{
			cancellationToken.ThrowIfCancellationRequested();

			using var request = requestFactory();
			using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
			timeoutCts.CancelAfter(_options.RequestTimeout);

			HttpResponseMessage response;
			try
			{
				response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
					.ConfigureAwait(false);
			}
			catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
			{
				if (attempt < _options.MaxRetries)
				{
					await DelayBeforeRetryAsync(attempt, null, cancellationToken).ConfigureAwait(false);
					continue;
				}

				throw new BackupStoreException(ProviderId, "timeout", "Google Drive REST API request timed out.", ex);
			}
			catch (HttpRequestException ex)
			{
				if (attempt < _options.MaxRetries)
				{
					await DelayBeforeRetryAsync(attempt, null, cancellationToken).ConfigureAwait(false);
					continue;
				}

				throw new BackupStoreException(ProviderId, "network-error", "Could not reach Google Drive over HTTPS.", ex);
			}

			if (IsTransientError(response) && attempt < _options.MaxRetries)
			{
				var retryAfter = ResolveRetryAfterDelay(response);
				response.Dispose();
				await DelayBeforeRetryAsync(attempt, retryAfter, cancellationToken).ConfigureAwait(false);
				continue;
			}

			return response;
		}
	}

	private async Task DelayBeforeRetryAsync(int attempt, TimeSpan? retryAfterDelay, CancellationToken cancellationToken)
	{
		var delay = retryAfterDelay ?? TimeSpan.FromMilliseconds(_options.InitialRetryDelay.TotalMilliseconds * Math.Pow(2, attempt));
		if (delay > _options.MaxRetryDelay)
		{
			delay = _options.MaxRetryDelay;
		}

		if (delay > TimeSpan.Zero)
		{
			await Task.Delay(delay, _timeProvider, cancellationToken).ConfigureAwait(false);
		}
	}

	private HttpRequestMessage CreateDriveGetRequest(string relativeEndpoint, string accessToken)
	{
		var request = new HttpRequestMessage(HttpMethod.Get, new Uri(_options.DriveApiBaseUri, relativeEndpoint));
		request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
		request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
		request.Headers.UserAgent.ParseAdd(DefaultUserAgent);
		return request;
	}

	private HttpRequestMessage CreateDriveJsonPostRequest(string relativeEndpoint, string accessToken, byte[] utf8Json)
	{
		var request = new HttpRequestMessage(HttpMethod.Post, new Uri(_options.DriveApiBaseUri, relativeEndpoint))
		{
			Content = new ByteArrayContent(utf8Json),
		};
		request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
		request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
		request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
		request.Headers.UserAgent.ParseAdd(DefaultUserAgent);
		return request;
	}

	private HttpRequestMessage CreateUploadMultipartRequest(
		string relativeEndpoint,
		string accessToken,
		string boundary,
		byte[] multipartBytes)
	{
		var request = new HttpRequestMessage(HttpMethod.Post, new Uri(_options.DriveUploadBaseUri, relativeEndpoint))
		{
			Content = new ByteArrayContent(multipartBytes),
		};
		request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse($"multipart/related; boundary={boundary}");
		request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
		request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
		request.Headers.UserAgent.ParseAdd(DefaultUserAgent);
		return request;
	}

	private static byte[] BuildMultipartRelatedPayload(string boundary, byte[] metadataJson, ReadOnlySpan<byte> fileBytes)
	{
		using var ms = new MemoryStream(metadataJson.Length + fileBytes.Length + 256);
		var header1 = Encoding.UTF8.GetBytes($"--{boundary}\r\nContent-Type: application/json; charset=UTF-8\r\n\r\n");
		var header2 = Encoding.UTF8.GetBytes($"\r\n--{boundary}\r\nContent-Type: application/json\r\n\r\n");
		var footer = Encoding.UTF8.GetBytes($"\r\n--{boundary}--\r\n");

		ms.Write(header1);
		ms.Write(metadataJson);
		ms.Write(header2);
		ms.Write(fileBytes);
		ms.Write(footer);
		return ms.ToArray();
	}

	private async Task<byte[]> ReadBoundedBodyAsync(HttpResponseMessage response, CancellationToken cancellationToken)
	{
		var maxBodyBytes = Math.Max(1024L * 1024L, _options.MaxEnvelopeBytes + (512 * 1024));
		if (response.Content.Headers.ContentLength is long declaredLength && declaredLength > maxBodyBytes)
		{
			throw new BackupStoreException(ProviderId, "response-too-large", "Google Drive API response exceeded size limit.");
		}

		await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
		using var memory = new MemoryStream();
		var buffer = new byte[81920];
		long totalRead = 0;

		while (true)
		{
			var read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
			if (read == 0)
			{
				break;
			}

			totalRead += read;
			if (totalRead > maxBodyBytes)
			{
				throw new BackupStoreException(ProviderId, "response-too-large", "Google Drive API response exceeded size limit.");
			}

			memory.Write(buffer, 0, read);
		}

		return memory.ToArray();
	}

	private void EnsureDriveSuccessOrThrow(HttpResponseMessage response, byte[] responseBytes, string actionName)
	{
		if (response.IsSuccessStatusCode)
		{
			return;
		}

		if (response.StatusCode == HttpStatusCode.Unauthorized)
		{
			throw new BackupStoreException(
				ProviderId,
				"reauth-required",
				"Google Drive authentication failed. Re-authorize your Google Drive account.");
		}

		if (response.StatusCode == HttpStatusCode.TooManyRequests)
		{
			throw new BackupStoreException(ProviderId, "rate-limited", "Google Drive API rate limit exceeded. Please retry later.");
		}

		if (response.StatusCode == HttpStatusCode.Forbidden)
		{
			throw new BackupStoreException(
				ProviderId,
				"forbidden",
				$"Google Drive denied permission to {actionName}. Ensure drive.file access is granted.");
		}

		if (response.StatusCode == HttpStatusCode.NotFound)
		{
			throw new BackupStoreException(ProviderId, "snapshot-not-found", "Requested Google Drive snapshot or folder was not found.");
		}

		throw new BackupStoreException(
			ProviderId,
			$"http-{(int)response.StatusCode}",
			$"Google Drive API failed to {actionName} with HTTP {(int)response.StatusCode}.");
	}

	private static void EnsureEnvelopeContainsNoCredentials(ReadOnlySpan<byte> serializedEnvelopeBytes, GoogleDriveBackupConfigSnapshot config)
	{
		var text = Encoding.UTF8.GetString(serializedEnvelopeBytes);
		if ((!string.IsNullOrEmpty(config.AccessToken) && text.Contains(config.AccessToken, StringComparison.Ordinal))
			|| (!string.IsNullOrEmpty(config.RefreshToken) && text.Contains(config.RefreshToken, StringComparison.Ordinal))
			|| (!string.IsNullOrEmpty(config.ClientSecret) && text.Contains(config.ClientSecret, StringComparison.Ordinal))
			|| text.Contains(config.OwnerRecoveryKey, StringComparison.Ordinal)
			|| HostExclusionPolicy.ContainsSensitiveContent(text))
		{
			throw new SnapshotLeakDetectedException(
				"Serialized encrypted snapshot envelope failed pre-transfer INV-4 secret check.");
		}
	}

	private static bool TryBuildDescriptorFromAppProperties(DriveFileDto file, out BackupSnapshotDescriptor? descriptor)
	{
		descriptor = null;
		var props = file.AppProperties;
		if (props is null
			|| !props.TryGetValue("dsv_snapshot_id", out var snapshotId)
			|| !props.TryGetValue("dsv_created_utc", out var createdRaw)
			|| !DateTimeOffset.TryParse(createdRaw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var createdUtc)
			|| !props.TryGetValue("dsv_origin_host", out var originHost)
			|| !props.TryGetValue("dsv_schema_version", out var schemaVersion)
			|| !props.TryGetValue("dsv_item_count", out var countRaw)
			|| !int.TryParse(countRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var itemCount)
			|| !props.TryGetValue("dsv_uncompressed_bytes", out var bytesRaw)
			|| !long.TryParse(bytesRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var uncompressedBytes)
			|| !props.TryGetValue("dsv_payload_sha256", out var payloadSha256))
		{
			return false;
		}

		long.TryParse(file.Size, NumberStyles.Integer, CultureInfo.InvariantCulture, out var encryptedBytes);
		descriptor = new BackupSnapshotDescriptor(
			snapshotId,
			GoogleDriveProviderId,
			file.Id!,
			createdUtc.ToUniversalTime(),
			originHost,
			schemaVersion,
			itemCount,
			uncompressedBytes,
			encryptedBytes,
			payloadSha256);
		return true;
	}

	private static bool IsTransientError(HttpResponseMessage response) =>
		response.StatusCode is HttpStatusCode.TooManyRequests
			or HttpStatusCode.BadGateway
			or HttpStatusCode.ServiceUnavailable
			or HttpStatusCode.GatewayTimeout;

	private TimeSpan? ResolveRetryAfterDelay(HttpResponseMessage response)
	{
		if (response.Headers.RetryAfter?.Delta is TimeSpan delta && delta > TimeSpan.Zero)
		{
			return delta;
		}

		if (response.Headers.RetryAfter?.Date is DateTimeOffset date)
		{
			var diff = date - _timeProvider.GetUtcNow();
			if (diff > TimeSpan.Zero)
			{
				return diff;
			}
		}

		return null;
	}

	private static string? TryReadOAuthErrorCode(byte[] responseBytes)
	{
		if (responseBytes.Length == 0)
		{
			return null;
		}

		try
		{
			using var doc = JsonDocument.Parse(responseBytes);
			if (doc.RootElement.TryGetProperty("error", out var errProp) && errProp.ValueKind == JsonValueKind.String)
			{
				return errProp.GetString();
			}
		}
		catch (JsonException)
		{
		}

		return null;
	}

	private GoogleDriveBackupConfigSnapshot RequireConfigured() =>
		_credentials.Current
		?? throw new BackupStoreException(ProviderId, "not-configured", "Google Drive backup is not configured.");

	public void Dispose() => _refreshLock.Dispose();

	private sealed record GoogleTokenEndpointResponse(
		[property: JsonPropertyName("access_token")] string? AccessToken,
		[property: JsonPropertyName("refresh_token")] string? RefreshToken,
		[property: JsonPropertyName("expires_in")] int ExpiresIn);

	private sealed record DriveCreateFileMetadata(
		string Name,
		string MimeType,
		string[]? Parents,
		Dictionary<string, string>? AppProperties);

	private sealed record DriveFileListResponse(DriveFileDto[]? Files);

	private sealed record DriveFileDto(
		string? Id,
		string? Name,
		string? Size,
		Dictionary<string, string>? AppProperties);
}
