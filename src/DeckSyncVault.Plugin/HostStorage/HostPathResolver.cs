using System.Runtime.InteropServices;
using MacroDeck.Plugin.Hosting;
using Microsoft.Extensions.Options;

namespace DeckSyncVault.Plugin.HostStorage;

/// <summary>
/// Resolved Macro Deck host and plugin storage locations.
/// </summary>
public sealed record HostPaths(
	string HostRootDirectory,
	string DataDirectory,
	string DatabaseFilePath,
	string? PluginDataDirectory);

/// <summary>
/// Resolves Macro Deck 3 host data paths across Windows, macOS, and Linux, honoring environment overrides.
/// </summary>
public sealed class HostPathResolver
{
	private const string MacroDeckFolderName = "MacroDeck";
	private const string SnapshotsFolderName = "snapshots";
	private const string ApplyStagingFolderName = "apply-staging";
	private const string AuditFolderName = "audit";
	private const string AuditLogFileName = "sync-audit.jsonl";

	private readonly HostStorageOptions _storageOptions;
	private readonly PluginHostOptions _hostOptions;
	private readonly Func<string, string?> _getEnvironmentVariable;
	private readonly Func<Environment.SpecialFolder, string> _getFolderPath;

	public HostPathResolver(
		IOptions<HostStorageOptions> storageOptions,
		IOptions<PluginHostOptions> hostOptions)
		: this(
			storageOptions.Value,
			hostOptions.Value,
			Environment.GetEnvironmentVariable,
			Environment.GetFolderPath)
	{
	}

	internal HostPathResolver(
		HostStorageOptions storageOptions,
		PluginHostOptions hostOptions,
		Func<string, string?> getEnvironmentVariable,
		Func<Environment.SpecialFolder, string> getFolderPath)
	{
		_storageOptions = storageOptions;
		_hostOptions = hostOptions;
		_getEnvironmentVariable = getEnvironmentVariable;
		_getFolderPath = getFolderPath;
	}

	/// <summary>
	/// Resolves and validates that the Macro Deck host root and its <c>data/</c> directory exist.
	/// </summary>
	public HostPaths ResolveAndValidateHostPaths()
	{
		var hostRoot = ResolveHostRootPath(GetCurrentPlatform());
		if (!Directory.Exists(hostRoot))
		{
			throw new HostDataNotFoundException(
				$"Macro Deck host data directory was not found at '{hostRoot}'.");
		}

		var dataDirectory = Path.Combine(hostRoot, "data");
		if (!Directory.Exists(dataDirectory))
		{
			throw new HostDataNotFoundException(
				$"Macro Deck 'data' directory was not found inside '{hostRoot}'.");
		}

		var databaseFilePath = Path.Combine(hostRoot, "database.db");
		var pluginDataDirectory = ResolvePluginDataDirectory();
		return new HostPaths(hostRoot, dataDirectory, databaseFilePath, pluginDataDirectory);
	}

	/// <summary>
	/// Resolves the target Macro Deck host root directory for the supplied operating system platform.
	/// </summary>
	public string ResolveHostRootPath(OSPlatform platform)
	{
		if (!string.IsNullOrWhiteSpace(_storageOptions.HostDataDirectoryOverride))
		{
			return Path.GetFullPath(_storageOptions.HostDataDirectoryOverride);
		}

		var envOverride = _getEnvironmentVariable(HostStorageOptions.HostDataDirectoryEnvironmentVariable);
		if (!string.IsNullOrWhiteSpace(envOverride))
		{
			return Path.GetFullPath(envOverride);
		}

		return ResolveDefaultHostRoot(platform, _getEnvironmentVariable, _getFolderPath);
	}

	/// <summary>
	/// Resolves the writable plugin snapshot root directory under <c>MACRO_DECK_PLUGIN_DATA_DIRECTORY</c>.
	/// </summary>
	public string ResolveSnapshotRootDirectory()
	{
		return Path.Combine(ResolveRequiredPluginDataDirectory("store pre-change snapshots"), SnapshotsFolderName);
	}

	/// <summary>
	/// Resolves the writable plugin apply-staging root directory under <c>MACRO_DECK_PLUGIN_DATA_DIRECTORY</c>.
	/// </summary>
	public string ResolveApplyStagingRootDirectory()
	{
		return Path.Combine(ResolveRequiredPluginDataDirectory("stage deck updates"), ApplyStagingFolderName);
	}

	/// <summary>
	/// Resolves the JSONL audit log file path (<c>audit/sync-audit.jsonl</c>) under
	/// <c>MACRO_DECK_PLUGIN_DATA_DIRECTORY</c>.
	/// </summary>
	public string ResolveAuditLogFilePath()
	{
		return Path.Combine(
			ResolveRequiredPluginDataDirectory("record sync audit telemetry"),
			AuditFolderName,
			AuditLogFileName);
	}

	/// <summary>
	/// Resolves the LAN sync state directory (<c>lan-sync/</c>) under <c>MACRO_DECK_PLUGIN_DATA_DIRECTORY</c>.
	/// </summary>
	public string ResolveLanSyncDirectory() =>
		Path.Combine(ResolveRequiredPluginDataDirectory("store LAN sync baselines and conflicts"), "lan-sync");

	/// <summary>
	/// Resolves the local-only LAN mTLS identity directory (<c>lan-identity/</c>) under <c>MACRO_DECK_PLUGIN_DATA_DIRECTORY</c>.
	/// </summary>
	public string ResolveLanIdentityDirectory() =>
		Path.Combine(ResolveRequiredPluginDataDirectory("store local LAN peer TLS identity"), "lan-identity");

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

	internal static string ResolveDefaultHostRoot(
		OSPlatform platform,
		Func<string, string?> getEnvironmentVariable,
		Func<Environment.SpecialFolder, string> getFolderPath)
	{
		if (platform == OSPlatform.Windows)
		{
			var appData = getFolderPath(Environment.SpecialFolder.ApplicationData);
			if (string.IsNullOrWhiteSpace(appData))
			{
				appData = getEnvironmentVariable("APPDATA") ?? string.Empty;
			}

			if (string.IsNullOrWhiteSpace(appData))
			{
				throw new HostDataNotFoundException("Unable to determine Windows AppData directory for Macro Deck.");
			}

			return Path.Combine(appData, MacroDeckFolderName);
		}

		if (platform == OSPlatform.OSX)
		{
			var home = ResolveHomeDirectory(getEnvironmentVariable, getFolderPath);
			return Path.Combine(home, "Library", "Application Support", MacroDeckFolderName);
		}

		if (platform == OSPlatform.Linux)
		{
			var xdgDataHome = getEnvironmentVariable("XDG_DATA_HOME");
			if (!string.IsNullOrWhiteSpace(xdgDataHome))
			{
				return Path.Combine(xdgDataHome, MacroDeckFolderName);
			}

			var home = ResolveHomeDirectory(getEnvironmentVariable, getFolderPath);
			return Path.Combine(home, ".local", "share", MacroDeckFolderName);
		}

		throw new PlatformNotSupportedException($"Unsupported operating system platform '{platform}'.");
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

	private static string ResolveHomeDirectory(
		Func<string, string?> getEnvironmentVariable,
		Func<Environment.SpecialFolder, string> getFolderPath)
	{
		var home = getFolderPath(Environment.SpecialFolder.UserProfile);
		if (string.IsNullOrWhiteSpace(home))
		{
			home = getEnvironmentVariable("HOME") ?? string.Empty;
		}

		if (string.IsNullOrWhiteSpace(home))
		{
			throw new HostDataNotFoundException("Unable to determine user home directory for Macro Deck.");
		}

		return home;
	}

	private static OSPlatform GetCurrentPlatform()
	{
		if (OperatingSystem.IsWindows())
		{
			return OSPlatform.Windows;
		}

		if (OperatingSystem.IsMacOS())
		{
			return OSPlatform.OSX;
		}

		if (OperatingSystem.IsLinux())
		{
			return OSPlatform.Linux;
		}

		throw new PlatformNotSupportedException("Unsupported operating system platform.");
	}
}
