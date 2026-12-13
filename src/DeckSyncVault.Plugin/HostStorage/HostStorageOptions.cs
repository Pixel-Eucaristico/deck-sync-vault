namespace DeckSyncVault.Plugin.HostStorage;

/// <summary>
/// Configuration overrides and retention bounds for Macro Deck host inspection and snapshot storage.
/// </summary>
public sealed class HostStorageOptions
{
	public const string HostDataDirectoryEnvironmentVariable = "MACRO_DECK_DATA_DIRECTORY";

	public const string PluginDataDirectoryEnvironmentVariable = "MACRO_DECK_PLUGIN_DATA_DIRECTORY";

	public const string PluginStateDirectoryEnvironmentVariable = "MACRO_DECK_PLUGIN_STATE_DIRECTORY";

	public string? HostDataDirectoryOverride { get; set; }

	public string? PluginDataDirectoryOverride { get; set; }

	public int MaxRetainedSnapshots { get; set; } = 20;
}
