namespace DeckSyncVault.Plugin.HostStorage;

/// <summary>
/// Immutable snapshot of the local-only Macro Deck MCP connection used to apply synced profiles,
/// folders, widgets, scripts, and automations live in memory without restarting Macro Deck.
/// Stored encrypted by the host config store and strictly excluded from all backups/sync (INV-4).
/// </summary>
public sealed record LocalMcpConfigSnapshot(
	Guid EntryId,
	Uri EndpointUri,
	string AccessToken);

/// <summary>
/// Thread-safe in-memory holder for the optional local Macro Deck MCP endpoint + access token.
/// </summary>
public sealed class LocalMcpCredentials
{
	public const string DefaultEndpointUrl = "http://127.0.0.1:8193/mcp";
	public const string HttpClientName = "DeckSyncVault.LocalMcp";

	private readonly Lock _lock = new();
	private LocalMcpConfigSnapshot? _current;

	public LocalMcpConfigSnapshot? Current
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

	public void Update(LocalMcpConfigSnapshot snapshot)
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
	/// Validates that the configured MCP endpoint targets ONLY the local loopback machine (127.0.0.1 / localhost / ::1)
	/// so local MCP tokens can never be exfiltrated to remote hosts (INV-4).
	/// </summary>
	public static bool TryParseLoopbackEndpoint(string? raw, out Uri endpointUri)
	{
		endpointUri = null!;
		var trimmed = string.IsNullOrWhiteSpace(raw) ? DefaultEndpointUrl : raw.Trim();

		if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var parsed))
		{
			return false;
		}

		if (!string.Equals(parsed.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
			&& !string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
		{
			return false;
		}

		if (!parsed.IsLoopback)
		{
			return false;
		}

		if (string.IsNullOrEmpty(parsed.AbsolutePath) || parsed.AbsolutePath == "/")
		{
			var builder = new UriBuilder(parsed) { Path = "/mcp" };
			parsed = builder.Uri;
		}

		endpointUri = parsed;
		return true;
	}

	public static bool IsValidTokenFormat(string? raw)
	{
		if (string.IsNullOrWhiteSpace(raw))
		{
			return false;
		}

		var trimmed = raw.Trim();
		return trimmed.Length is >= 16 and <= 256 && !trimmed.Any(char.IsWhiteSpace);
	}
}
