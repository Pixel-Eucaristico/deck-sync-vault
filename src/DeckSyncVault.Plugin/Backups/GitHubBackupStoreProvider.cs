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
/// Off-machine encrypted snapshot store backed by a private GitHub repository over REST API v3
/// using .NET BCL <see cref="IHttpClientFactory"/> (E02-REQ-05, AD-4, INV-4, INV-7).
/// </summary>
public sealed class GitHubBackupStoreProvider : IBackupStoreProvider
{
	public const string GitHubProviderId = "github";
	public const string SnapshotFileSuffix = ".dsv.json";
	private const string DefaultUserAgent = "DeckSyncVault-MacroDeck-Plugin/1.0";
	private const string GitHubApiVersion = "2022-11-28";

	private static readonly JsonSerializerOptions JsonOptions = new()
	{
		PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
		PropertyNameCaseInsensitive = true,
		DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
	};

	private readonly IHttpClientFactory _httpClientFactory;
	private readonly GitHubBackupCredentials _credentials;
	private readonly GitHubBackupOptions _options;
	private readonly TimeProvider _timeProvider;
	private readonly ILogger _logger;

	public GitHubBackupStoreProvider(
		IHttpClientFactory httpClientFactory,
		GitHubBackupCredentials credentials,
		IOptions<GitHubBackupOptions> options,
		TimeProvider timeProvider,
		ILogger logger)
	{
		_httpClientFactory = httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory));
		_credentials = credentials ?? throw new ArgumentNullException(nameof(credentials));
		_options = options?.Value ?? throw new ArgumentNullException(nameof(options));
		_timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
		_logger = (logger ?? throw new ArgumentNullException(nameof(logger))).ForContext<GitHubBackupStoreProvider>();
	}

	public string ProviderId => GitHubProviderId;

	/// <summary>
	/// Validates connectivity, authentication, and private repository visibility for the currently active configuration.
	/// </summary>
	public Task<BackupConnectionStatus> ValidateConnectionAsync(CancellationToken cancellationToken = default)
	{
		var config = _credentials.Current;
		if (config is null)
		{
			return Task.FromResult(new BackupConnectionStatus(
				IsReachable: false,
				IsPrivate: false,
				ProviderId,
				Summary: "GitHub backup is not configured.",
				ErrorCode: "not-configured"));
		}

		return ValidateConnectionAsync(config, userAgent: null, cancellationToken);
	}

	/// <summary>
	/// Validates connectivity, authentication, push permissions, and private visibility for a candidate configuration.
	/// Never logs or echoes credentials (INV-4).
	/// </summary>
	public async Task<BackupConnectionStatus> ValidateConnectionAsync(
		GitHubBackupConfigSnapshot config,
		string? userAgent = null,
		CancellationToken cancellationToken = default)
	{
		ArgumentNullException.ThrowIfNull(config);

		try
		{
			var repo = await GetRepositoryMetadataAsync(config, userAgent, cancellationToken).ConfigureAwait(false);
			if (!repo.Private)
			{
				return new BackupConnectionStatus(
					IsReachable: true,
					IsPrivate: false,
					ProviderId,
					Summary: $"Repository '{config.FullRepositoryName}' is public. Deck Sync Vault requires a private repository.",
					ErrorCode: "repository-public");
			}

			if (repo.Permissions is not null && !repo.Permissions.Push)
			{
				return new BackupConnectionStatus(
					IsReachable: true,
					IsPrivate: true,
					ProviderId,
					Summary: $"Token does not have push permission on '{config.FullRepositoryName}'.",
					ErrorCode: "forbidden");
			}

			return new BackupConnectionStatus(
				IsReachable: true,
				IsPrivate: true,
				ProviderId,
				Summary: $"Connected to private GitHub repository '{config.FullRepositoryName}'.");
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
	/// Verifies the target GitHub repository is private and uploads a dated encrypted envelope via REST API v3.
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

		var repo = await GetRepositoryMetadataAsync(config, userAgent: null, cancellationToken).ConfigureAwait(false);
		if (!repo.Private)
		{
			throw new BackupStoreException(
				ProviderId,
				"repository-public",
				$"Refused backup upload: GitHub repository '{config.FullRepositoryName}' is public (INV-7).");
		}

		var remotePath = BuildRemoteSnapshotPath(config.PathPrefix, envelope.CreatedUtc, envelope.SnapshotId);
		var encodedPath = EncodeGitHubPath(remotePath);
		var endpoint = $"repos/{Uri.EscapeDataString(config.Owner)}/{Uri.EscapeDataString(config.Repository)}/contents/{encodedPath}";

		var commitMessage = $"Deck Sync Vault encrypted snapshot {envelope.SnapshotId} ({envelope.OriginHostId})";
		var requestBody = new PutContentsRequest(
			Message: commitMessage,
			Content: Convert.ToBase64String(serializedEnvelopeBytes.Span),
			Branch: config.Branch);

		var bodyBytes = JsonSerializer.SerializeToUtf8Bytes(requestBody, JsonOptions);

		using var response = await SendWithRetryAsync(
				() => CreateJsonRequest(HttpMethod.Put, endpoint, config.PersonalAccessToken, bodyBytes, userAgent: null),
				cancellationToken)
			.ConfigureAwait(false);

		var responseBytes = await ReadBoundedBodyAsync(response, cancellationToken).ConfigureAwait(false);
		EnsureSuccessOrThrow(response, responseBytes, config.FullRepositoryName, "upload snapshot");

		var putResponse = JsonSerializer.Deserialize<PutContentsResponse>(responseBytes, JsonOptions);
		var commitSha = putResponse?.Commit?.Sha;
		var uploadedAtUtc = _timeProvider.GetUtcNow().ToUniversalTime();

		var descriptor = new BackupSnapshotDescriptor(
			envelope.SnapshotId,
			ProviderId,
			remotePath,
			envelope.CreatedUtc.ToUniversalTime(),
			envelope.OriginHostId,
			envelope.HostSchemaVersion,
			envelope.ItemCount,
			envelope.TotalUncompressedBytes,
			serializedEnvelopeBytes.Length,
			envelope.PayloadSha256);

		_logger.Information(
			"Uploaded encrypted snapshot {SnapshotId} ({Bytes} bytes) to private GitHub repo {Repository} on branch {Branch}.",
			envelope.SnapshotId,
			serializedEnvelopeBytes.Length,
			config.FullRepositoryName,
			config.Branch);

		return new BackupUploadResult(descriptor, uploadedAtUtc, commitSha);
	}

	/// <summary>
	/// Lists encrypted snapshots stored under the configured GitHub repository prefix, ordered newest-first.
	/// </summary>
	public async Task<IReadOnlyList<BackupSnapshotDescriptor>> ListSnapshotsAsync(CancellationToken cancellationToken = default)
	{
		var config = RequireConfigured();
		var repo = await GetRepositoryMetadataAsync(config, userAgent: null, cancellationToken).ConfigureAwait(false);
		if (!repo.Private)
		{
			throw new BackupStoreException(
				ProviderId,
				"repository-public",
				$"Refused snapshot listing: GitHub repository '{config.FullRepositoryName}' is public (INV-7).");
		}

		var treeEndpoint = $"repos/{Uri.EscapeDataString(config.Owner)}/{Uri.EscapeDataString(config.Repository)}/git/trees/{Uri.EscapeDataString(config.Branch)}?recursive=1";
		using var treeResponse = await SendWithRetryAsync(
				() => CreateRequest(HttpMethod.Get, treeEndpoint, config.PersonalAccessToken, userAgent: null),
				cancellationToken)
			.ConfigureAwait(false);

		if (treeResponse.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Conflict)
		{
			// Empty repository or uninitialized branch has zero snapshots yet.
			return [];
		}

		var treeBytes = await ReadBoundedBodyAsync(treeResponse, cancellationToken).ConfigureAwait(false);
		EnsureSuccessOrThrow(treeResponse, treeBytes, config.FullRepositoryName, "list snapshots");

		var tree = JsonSerializer.Deserialize<GitTreeResponse>(treeBytes, JsonOptions);
		if (tree?.Tree is null || tree.Tree.Length == 0)
		{
			return [];
		}

		var prefixWithSlash = config.PathPrefix + "/";
		var candidatePaths = tree.Tree
			.Where(e => string.Equals(e.Type, "blob", StringComparison.OrdinalIgnoreCase)
				&& !string.IsNullOrWhiteSpace(e.Path)
				&& e.Path.StartsWith(prefixWithSlash, StringComparison.Ordinal)
				&& e.Path.EndsWith(SnapshotFileSuffix, StringComparison.OrdinalIgnoreCase))
			.Select(static e => e.Path!)
			.OrderByDescending(static p => p, StringComparer.Ordinal)
			.ToArray();

		var descriptors = new List<BackupSnapshotDescriptor>(candidatePaths.Length);
		foreach (var path in candidatePaths)
		{
			cancellationToken.ThrowIfCancellationRequested();

			var rawBytes = await DownloadByPathAsync(config, path, cancellationToken).ConfigureAwait(false);
			var envelope = SnapshotEnvelopeCipher.DeserializeEnvelope(rawBytes.Span);
			descriptors.Add(new BackupSnapshotDescriptor(
				envelope.SnapshotId,
				ProviderId,
				path,
				envelope.CreatedUtc.ToUniversalTime(),
				envelope.OriginHostId,
				envelope.HostSchemaVersion,
				envelope.ItemCount,
				envelope.TotalUncompressedBytes,
				rawBytes.Length,
				envelope.PayloadSha256));
		}

		descriptors.Sort(static (left, right) => right.CreatedUtc.CompareTo(left.CreatedUtc));
		return descriptors;
	}

	/// <summary>
	/// Downloads the raw serialized <see cref="EncryptedSnapshotEnvelope"/> bytes for <paramref name="descriptor"/>.
	/// </summary>
	public async Task<ReadOnlyMemory<byte>> DownloadSnapshotAsync(
		BackupSnapshotDescriptor descriptor,
		CancellationToken cancellationToken = default)
	{
		ArgumentNullException.ThrowIfNull(descriptor);

		var config = RequireConfigured();
		var repo = await GetRepositoryMetadataAsync(config, userAgent: null, cancellationToken).ConfigureAwait(false);
		if (!repo.Private)
		{
			throw new BackupStoreException(
				ProviderId,
				"repository-public",
				$"Refused snapshot download: GitHub repository '{config.FullRepositoryName}' is public (INV-7).");
		}

		return await DownloadByPathAsync(config, descriptor.RemoteLocator, cancellationToken).ConfigureAwait(false);
	}

	internal static string BuildRemoteSnapshotPath(string pathPrefix, DateTimeOffset createdUtc, string snapshotId)
	{
		var dateFolder = createdUtc.ToUniversalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
		return $"{pathPrefix}/{dateFolder}/{snapshotId}{SnapshotFileSuffix}";
	}

	private async Task<ReadOnlyMemory<byte>> DownloadByPathAsync(
		GitHubBackupConfigSnapshot config,
		string remotePath,
		CancellationToken cancellationToken)
	{
		var encodedPath = EncodeGitHubPath(remotePath);
		var endpoint = $"repos/{Uri.EscapeDataString(config.Owner)}/{Uri.EscapeDataString(config.Repository)}/contents/{encodedPath}?ref={Uri.EscapeDataString(config.Branch)}";

		using var response = await SendWithRetryAsync(
				() => CreateRequest(HttpMethod.Get, endpoint, config.PersonalAccessToken, userAgent: null),
				cancellationToken)
			.ConfigureAwait(false);

		var responseBytes = await ReadBoundedBodyAsync(response, cancellationToken).ConfigureAwait(false);
		EnsureSuccessOrThrow(response, responseBytes, config.FullRepositoryName, "download snapshot");

		var contentResponse = JsonSerializer.Deserialize<GetContentsResponse>(responseBytes, JsonOptions);
		if (contentResponse is null || string.IsNullOrWhiteSpace(contentResponse.Content))
		{
			throw new BackupStoreException(ProviderId, "empty-remote-content", $"Remote snapshot '{remotePath}' returned empty content.");
		}

		var cleanedBase64 = contentResponse.Content.Replace("\n", string.Empty, StringComparison.Ordinal)
			.Replace("\r", string.Empty, StringComparison.Ordinal);

		byte[] decoded;
		try
		{
			decoded = Convert.FromBase64String(cleanedBase64);
		}
		catch (FormatException ex)
		{
			throw new BackupStoreException(ProviderId, "invalid-remote-content", $"Remote snapshot '{remotePath}' is not valid base64.", ex);
		}

		if (decoded.Length > _options.MaxEnvelopeBytes)
		{
			throw new BackupStoreException(
				ProviderId,
				"payload-too-large",
				$"Downloaded snapshot '{remotePath}' exceeds maximum allowed size of {_options.MaxEnvelopeBytes} bytes.");
		}

		return decoded;
	}

	private async Task<RepositoryResponse> GetRepositoryMetadataAsync(
		GitHubBackupConfigSnapshot config,
		string? userAgent,
		CancellationToken cancellationToken)
	{
		var endpoint = $"repos/{Uri.EscapeDataString(config.Owner)}/{Uri.EscapeDataString(config.Repository)}";
		using var response = await SendWithRetryAsync(
				() => CreateRequest(HttpMethod.Get, endpoint, config.PersonalAccessToken, userAgent),
				cancellationToken)
			.ConfigureAwait(false);

		var responseBytes = await ReadBoundedBodyAsync(response, cancellationToken).ConfigureAwait(false);
		EnsureSuccessOrThrow(response, responseBytes, config.FullRepositoryName, "inspect repository");

		var repo = JsonSerializer.Deserialize<RepositoryResponse>(responseBytes, JsonOptions);
		if (repo is null)
		{
			throw new BackupStoreException(ProviderId, "invalid-response", "GitHub repository metadata response was empty.");
		}

		return repo;
	}

	private async Task<HttpResponseMessage> SendWithRetryAsync(
		Func<HttpRequestMessage> requestFactory,
		CancellationToken cancellationToken)
	{
		var client = _httpClientFactory.CreateClient(GitHubBackupOptions.HttpClientName);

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
					await DelayBeforeRetryAsync(attempt, retryAfterDelay: null, cancellationToken).ConfigureAwait(false);
					continue;
				}

				throw new BackupStoreException(ProviderId, "timeout", "GitHub REST API request timed out.", ex);
			}
			catch (HttpRequestException ex)
			{
				if (attempt < _options.MaxRetries)
				{
					await DelayBeforeRetryAsync(attempt, retryAfterDelay: null, cancellationToken).ConfigureAwait(false);
					continue;
				}

				throw new BackupStoreException(ProviderId, "network-error", "Could not reach the GitHub REST API over HTTPS.", ex);
			}

			if (IsTransientRateLimitOrServerError(response) && attempt < _options.MaxRetries)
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

	private HttpRequestMessage CreateRequest(HttpMethod method, string relativeEndpoint, string personalAccessToken, string? userAgent)
	{
		var requestUri = new Uri(_options.ApiBaseUri, relativeEndpoint);
		var request = new HttpRequestMessage(method, requestUri);
		request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", personalAccessToken);
		request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
		request.Headers.Add("X-GitHub-Api-Version", GitHubApiVersion);
		request.Headers.UserAgent.ParseAdd(string.IsNullOrWhiteSpace(userAgent) ? DefaultUserAgent : userAgent.Trim());
		return request;
	}

	private HttpRequestMessage CreateJsonRequest(
		HttpMethod method,
		string relativeEndpoint,
		string personalAccessToken,
		byte[] utf8JsonBody,
		string? userAgent)
	{
		var request = CreateRequest(method, relativeEndpoint, personalAccessToken, userAgent);
		request.Content = new ByteArrayContent(utf8JsonBody);
		request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
		return request;
	}

	private async Task<byte[]> ReadBoundedBodyAsync(HttpResponseMessage response, CancellationToken cancellationToken)
	{
		var maxBodyBytes = Math.Max(1024L * 1024L, (_options.MaxEnvelopeBytes * 2) + (256 * 1024));
		if (response.Content.Headers.ContentLength is long declaredLength && declaredLength > maxBodyBytes)
		{
			throw new BackupStoreException(
				ProviderId,
				"response-too-large",
				$"GitHub API response ({declaredLength} bytes) exceeded the allowed size cap.");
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
				throw new BackupStoreException(
					ProviderId,
					"response-too-large",
					"GitHub API response exceeded the allowed size cap.");
			}

			memory.Write(buffer, 0, read);
		}

		return memory.ToArray();
	}

	private void EnsureSuccessOrThrow(
		HttpResponseMessage response,
		byte[] responseBytes,
		string repositoryName,
		string actionName)
	{
		if (response.IsSuccessStatusCode)
		{
			return;
		}

		var statusCode = (int)response.StatusCode;
		var apiMessage = TryReadSanitizedErrorMessage(responseBytes);

		if (response.StatusCode == HttpStatusCode.Unauthorized)
		{
			throw new BackupStoreException(
				ProviderId,
				"unauthorized",
				"GitHub authentication failed. Check that your personal access token is valid and not expired.");
		}

		if (response.StatusCode == HttpStatusCode.TooManyRequests || IsRateLimitedForbidden(response))
		{
			throw new BackupStoreException(
				ProviderId,
				"rate-limited",
				"GitHub REST API rate limit exceeded. Please retry later.");
		}

		if (response.StatusCode == HttpStatusCode.Forbidden)
		{
			throw new BackupStoreException(
				ProviderId,
				"forbidden",
				$"GitHub denied permission to {actionName} on '{repositoryName}'. Ensure the token grants Contents Read and Write.");
		}

		if (response.StatusCode == HttpStatusCode.NotFound)
		{
			throw new BackupStoreException(
				ProviderId,
				"repository-not-found",
				$"GitHub repository or target branch for '{repositoryName}' was not found or is inaccessible.");
		}

		throw new BackupStoreException(
			ProviderId,
			$"http-{statusCode}",
			$"GitHub API failed to {actionName} with HTTP {statusCode}" + (string.IsNullOrEmpty(apiMessage) ? "." : $": {apiMessage}"));
	}

	private static void EnsureEnvelopeContainsNoCredentials(ReadOnlySpan<byte> serializedEnvelopeBytes, GitHubBackupConfigSnapshot config)
	{
		var text = Encoding.UTF8.GetString(serializedEnvelopeBytes);
		if (text.Contains(config.PersonalAccessToken, StringComparison.Ordinal)
			|| text.Contains(config.OwnerRecoveryKey, StringComparison.Ordinal)
			|| HostExclusionPolicy.ContainsSensitiveContent(text))
		{
			throw new SnapshotLeakDetectedException(
				"Serialized encrypted snapshot envelope failed pre-transfer INV-4 secret check.");
		}
	}

	private static bool IsTransientRateLimitOrServerError(HttpResponseMessage response) =>
		response.StatusCode is HttpStatusCode.TooManyRequests
			or HttpStatusCode.BadGateway
			or HttpStatusCode.ServiceUnavailable
			or HttpStatusCode.GatewayTimeout
		|| IsRateLimitedForbidden(response);

	private static bool IsRateLimitedForbidden(HttpResponseMessage response) =>
		response.StatusCode == HttpStatusCode.Forbidden
		&& response.Headers.TryGetValues("X-RateLimit-Remaining", out var remaining)
		&& remaining.Any(static v => string.Equals(v.Trim(), "0", StringComparison.Ordinal));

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

	private static string EncodeGitHubPath(string path) =>
		string.Join('/', path.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.EscapeDataString));

	private static string TryReadSanitizedErrorMessage(byte[] responseBytes)
	{
		if (responseBytes.Length == 0)
		{
			return string.Empty;
		}

		try
		{
			using var doc = JsonDocument.Parse(responseBytes);
			if (doc.RootElement.TryGetProperty("message", out var msgProp) && msgProp.ValueKind == JsonValueKind.String)
			{
				var message = msgProp.GetString() ?? string.Empty;
				if (HostExclusionPolicy.ContainsSensitiveContent(message))
				{
					return "redacted-error";
				}

				return message.Length > 160 ? message[..160] : message;
			}
		}
		catch (JsonException)
		{
		}

		return string.Empty;
	}

	private GitHubBackupConfigSnapshot RequireConfigured() =>
		_credentials.Current
		?? throw new BackupStoreException(ProviderId, "not-configured", "GitHub backup is not configured.");

	private sealed record RepositoryResponse(
		bool Private,
		string? DefaultBranch,
		RepositoryPermissionsResponse? Permissions);

	private sealed record RepositoryPermissionsResponse(bool Push, bool Pull);

	private sealed record PutContentsRequest(
		string Message,
		string Content,
		string Branch);

	private sealed record PutContentsResponse(CommitResponse? Commit);

	private sealed record CommitResponse(string? Sha);

	private sealed record GitTreeResponse(GitTreeEntry[]? Tree);

	private sealed record GitTreeEntry(string? Path, string? Type);

	private sealed record GetContentsResponse(string? Content, string? Encoding);
}
