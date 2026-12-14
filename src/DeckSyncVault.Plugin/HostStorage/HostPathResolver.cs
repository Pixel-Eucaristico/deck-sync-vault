using MacroDeck.Plugin.Hosting;
using Microsoft.Extensions.Options;

namespace DeckSyncVault.Plugin.HostStorage;

/// <summary>
/// Resolves Deck Sync Vault's own plugin-private storage locations under
/// <c>MACRO_DECK_PLUGIN_DATA_DIRECTORY</c> (or <see cref="PluginHostOptions.DataDirectory"/> /
/// <see cref="HostStorageOptions.PluginDataDirectoryOverride"/>). Never accesses Macro Deck's
/// internal host directories, <c>data/</c>, or <c>database.db</c>.
/// </summary>
public sealed class HostPathResolver
{
	private const string SnapshotsFolderName = "snapshots";
	private const string AuditFolderName = "audit";
	private const string AuditLogFileName = "sync-audit.jsonl";
	private const string LanSyncFolderName = "lan-sync";
	private const string LanIdentityFolderName = "lan-identity";

	private readonly HostStorageOptions _storageOptions;
	private readonly PluginHostOptions _hostOptions;
	private readonly Func<string, string?> _getEnvironmentVariable;

	public HostPathResolver(
		IOptions<HostStorageOptions> storageOptions,
		IOptions<PluginHostOptions> hostOptions)
		: this(
			storageOptions.Value,
			hostOptions.Value,
			Environment.GetEnvironmentVariable)
	{
	}

	internal HostPathResolver(
		HostStorageOptions storageOptions,
		PluginHostOptions hostOptions,
		Func<string, string?> getEnvironmentVariable)
	{
		_storageOptions = storageOptions;
		_hostOptions = hostOptions;
		_getEnvironmentVariable = getEnvironmentVariable;
	}

	/// <summary>
	/// Resolves the writable plugin snapshot root directory (<c>snapshots/</c>) under plugin-private storage.
	/// </summary>
	public string ResolveSnapshotRootDirectory() =>
		Path.Combine(ResolveRequiredPluginDataDirectory("store pre-change snapshots"), SnapshotsFolderName);

	/// <summary>
	/// Resolves the JSONL audit log file path (<c>audit/sync-audit.jsonl</c>) under plugin-private storage.
	/// </summary>
	public string ResolveAuditLogFilePath() =>
		Path.Combine(
			ResolveRequiredPluginDataDirectory("record sync audit telemetry"),
			AuditFolderName,
			AuditLogFileName);

	/// <summary>
	/// Resolves the LAN sync state directory (<c>lan-sync/</c>) under plugin-private storage.
	/// </summary>
	public string ResolveLanSyncDirectory() =>
		Path.Combine(ResolveRequiredPluginDataDirectory("store LAN sync baselines and conflicts"), LanSyncFolderName);

	/// <summary>
	/// Resolves the local-only LAN mTLS identity directory (<c>lan-identity/</c>) under plugin-private storage.
	/// </summary>
	public string ResolveLanIdentityDirectory() =>
		Path.Combine(ResolveRequiredPluginDataDirectory("store local LAN peer TLS identity"), LanIdentityFolderName);

	/// <summary>
	/// Returns the configured plugin data directory if available, or <see langword="null"/> when unconfigured.
	/// </summary>
	public string? TryResolvePluginDataDirectory()
	{
		var pluginDataDirectory = ResolvePluginDataDirectory();
		return string.IsNullOrWhiteSpace(pluginDataDirectory) ? null : Path.GetFullPath(pluginDataDirectory);
	}

	private string ResolveRequiredPluginDataDirectory(string operationDescription)
	{
		var pluginDataDirectory = ResolvePluginDataDirectory();
		if (string.IsNullOrWhiteSpace(pluginDataDirectory))
		{
			throw new InvalidOperationException(
				$"{HostStorageOptions.PluginDataDirectoryEnvironmentVariable} is not configured; cannot {operationDescription}.");
		}

		return Path.GetFullPath(pluginDataDirectory);
	}

	private string? ResolvePluginDataDirectory()
	{
		if (!string.IsNullOrWhiteSpace(_storageOptions.PluginDataDirectoryOverride))
		{
			return _storageOptions.PluginDataDirectoryOverride;
		}

		if (!string.IsNullOrWhiteSpace(_hostOptions.DataDirectory))
		{
			return _hostOptions.DataDirectory;
		}

		var envValue = _getEnvironmentVariable(HostStorageOptions.PluginDataDirectoryEnvironmentVariable);
		if (!string.IsNullOrWhiteSpace(envValue))
		{
			return envValue;
		}

		if (!string.IsNullOrWhiteSpace(_hostOptions.StateDirectory))
		{
			return _hostOptions.StateDirectory;
		}

		var stateEnvValue = _getEnvironmentVariable(HostStorageOptions.PluginStateDirectoryEnvironmentVariable);
		return string.IsNullOrWhiteSpace(stateEnvValue) ? null : stateEnvValue;
	}
}
