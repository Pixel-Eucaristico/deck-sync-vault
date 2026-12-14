namespace DeckSyncVault.Plugin.HostStorage;

/// <summary>
/// Configuration overrides and retention bounds for plugin-private snapshot and sync storage.
/// </summary>
public sealed class HostStorageOptions
{
	public const string PluginDataDirectoryEnvironmentVariable = "MACRO_DECK_PLUGIN_DATA_DIRECTORY";

	public const string PluginStateDirectoryEnvironmentVariable = "MACRO_DECK_PLUGIN_STATE_DIRECTORY";

	public string? PluginDataDirectoryOverride { get; set; }

	public int MaxRetainedSnapshots { get; set; } = 20;
}
