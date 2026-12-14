using System.Text.Json;

namespace DeckSyncVault.Plugin.Tests;

/// <summary>
/// Test fixture providing an isolated plugin-private data directory (<c>MACRO_DECK_PLUGIN_DATA_DIRECTORY</c>)
/// and an in-memory <see cref="FakeMacroDeckMcpServer"/> implementing <c>macrodeck-mcp/1</c>.
/// Never creates or touches a Macro Deck host <c>data/</c> folder or <c>database.db</c>.
/// </summary>
internal sealed class MacroDeckFixtureBuilder : IDisposable
{
	public string RootDirectory { get; }

	public string PluginDataDirectory { get; }

	public FakeMacroDeckMcpServer McpServer { get; } = new();

	public MacroDeckFixtureBuilder()
	{
		RootDirectory = Path.Combine(Path.GetTempPath(), "deck-sync-vault-tests", Guid.NewGuid().ToString("N"));
		PluginDataDirectory = Path.Combine(RootDirectory, "PluginData");
		Directory.CreateDirectory(PluginDataDirectory);
	}

	public MacroDeckFixtureBuilder WithStandardDeck()
	{
		McpServer.WithStandardDeck();
		return this;
	}

	public static string CreateValidProfileJson(string id, string name) =>
		JsonSerializer.Serialize(new
		{
			id,
			name,
			defaultColumns = 5,
			defaultRows = 3,
			folders = new[]
			{
				new
				{
					id = "folder-root",
					name = "Home",
					isDefault = true,
					parentId = (string?)null,
					widgets = Array.Empty<object>(),
				},
			},
		});

	public void Dispose()
	{
		McpServer.Dispose();
		try
		{
			if (Directory.Exists(RootDirectory))
			{
				Directory.Delete(RootDirectory, recursive: true);
			}
		}
		catch (IOException)
		{
		}
	}
}
