using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace DeckSyncVault.Plugin.Tests;

internal sealed class MacroDeckFixtureBuilder : IDisposable
{
	public string RootDirectory { get; }
	public string HostRootDirectory { get; }
	public string DataDirectory { get; }
	public string PluginDataDirectory { get; }
	public string DatabaseFilePath { get; }

	public MacroDeckFixtureBuilder()
	{
		RootDirectory = Path.Combine(Path.GetTempPath(), "deck-sync-vault-tests", Guid.NewGuid().ToString("N"));
		HostRootDirectory = Path.Combine(RootDirectory, "MacroDeckHost");
		DataDirectory = Path.Combine(HostRootDirectory, "data");
		PluginDataDirectory = Path.Combine(RootDirectory, "PluginData");
		DatabaseFilePath = Path.Combine(HostRootDirectory, "database.db");

		Directory.CreateDirectory(DataDirectory);
		Directory.CreateDirectory(PluginDataDirectory);
	}

	public MacroDeckFixtureBuilder WithStandardLayout(bool includeSecretsAndExcluded = true)
	{
		WriteFileUnderData("profiles/78431ebb-0ebd-4767-86ca-3ba89997f6b0.json", CreateValidProfileJson("78431ebb-0ebd-4767-86ca-3ba89997f6b0", "Main"));
		WriteFileUnderData("automations/morning-routine.json", """{"id":"morning-routine","enabled":true}""");
		WriteFileUnderData("fonts/custom-font.ttf", "font-bytes");
		WriteFileUnderData("icons/packs/0199b6f2-7c1e-7a3d-9e51-5f0c2a8d4b61/pack.json", """{"name":"Default Icons"}""");
		WriteFileUnderData("icons/packs/0199b6f2-7c1e-7a3d-9e51-5f0c2a8d4b61/icons/sample/128.webp", "webp-bytes");
		WriteFileUnderData("integration-data/app.macro-deck.system/system-audio-devices.json", """{"devices":[]}""");
		WriteFileUnderData("scripts/toggle-mic.json", """{"id":"toggle-mic"}""");

		if (includeSecretsAndExcluded)
		{
			WriteFileUnderHost("keys/host-identity.pem", string.Concat("-----", "BEGIN PRIVATE KEY-----\nTESTSYNTHETICKEYDATA\n-----", "END PRIVATE KEY-----\n"));
			WriteFileUnderHost("companion-app/pairings.json", """{"deviceId":"tablet-1","pairingSecret":"synthetic-pairing-secret"}""");
			WriteFileUnderHost("config/host-settings.json", """{"port":8193}""");
			WriteFileUnderHost("logs/host-20261211.log", "2026-12-11 log line");
			WriteFileUnderHost("backups/manual.macroDeckBackup", "backup-bytes");
			WriteFileUnderHost("restore.lock", "locked");
			WriteFileUnderData("profiles/secret-approvals/backfilled/approval.json", """{"approved":true}""");
			WriteFileUnderData("automations/secret-approvals/backfilled/approval.json", """{"approved":true}""");
			WriteFileUnderData("scripts/secret-approvals/backfilled/approval.json", """{"approved":true}""");
			WriteFileUnderData("icons/staging/pending.webp", "staging-bytes");
			WriteFileUnderData("profiles/temp.json.tmp", "tmp-bytes");
			WriteFileUnderData("unrecognized-top-folder/notes.txt", "should-not-sync");
		}

		return this;
	}

	public MacroDeckFixtureBuilder WithDatabaseMigrations(params string[] migrationIds)
	{
		var connectionString = new SqliteConnectionStringBuilder
		{
			DataSource = DatabaseFilePath,
			Pooling = false,
		}.ToString();

		using var connection = new SqliteConnection(connectionString);
		connection.Open();

		using var createCmd = connection.CreateCommand();
		createCmd.CommandText =
			"""
			CREATE TABLE IF NOT EXISTS __EFMigrationsHistory (
				MigrationId TEXT NOT NULL PRIMARY KEY,
				ProductVersion TEXT NOT NULL
			);
			CREATE TABLE IF NOT EXISTS app_user (Id TEXT PRIMARY KEY, Username TEXT NOT NULL);
			CREATE TABLE IF NOT EXISTS device (Id TEXT PRIMARY KEY, Name TEXT NOT NULL);
			CREATE TABLE IF NOT EXISTS secret (Id TEXT PRIMARY KEY, Value TEXT NOT NULL);
			CREATE TABLE IF NOT EXISTS refresh_token (Id TEXT PRIMARY KEY, TokenHash TEXT NOT NULL);
			CREATE TABLE IF NOT EXISTS plugin_access_token (Id TEXT PRIMARY KEY, TokenHash TEXT NOT NULL);
			CREATE TABLE IF NOT EXISTS mcp_access_token (Id TEXT PRIMARY KEY, TokenHash TEXT NOT NULL);
			CREATE TABLE IF NOT EXISTS plugin_registration (Id TEXT PRIMARY KEY, PluginId TEXT NOT NULL);
			INSERT OR REPLACE INTO secret (Id, Value) VALUES ('s1', 'synthetic-db-secret-value');
			INSERT OR REPLACE INTO device (Id, Name) VALUES ('d1', 'Synthetic Tablet');
			""";
		createCmd.ExecuteNonQuery();

		foreach (var migrationId in migrationIds)
		{
			using var insertCmd = connection.CreateCommand();
			insertCmd.CommandText = "INSERT OR REPLACE INTO __EFMigrationsHistory (MigrationId, ProductVersion) VALUES ($id, '10.0.13');";
			insertCmd.Parameters.AddWithValue("$id", migrationId);
			insertCmd.ExecuteNonQuery();
		}

		return this;
	}

	public MacroDeckFixtureBuilder WithSupported312Migrations() =>
		WithDatabaseMigrations(
			"20261017111127_Initial",
			"20261027202147_AddPluginTrustRecordSigner",
			"20261028173445_AddMcpAccessTokens",
			"20261127204435_AddDeviceStarterProfilePending");

	public void WriteFileUnderHost(string relativePath, string content)
	{
		var fullPath = Path.Combine(HostRootDirectory, relativePath.Replace('/', Path.DirectorySeparatorChar));
		Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
		File.WriteAllText(fullPath, content);
	}

	public void WriteFileUnderData(string relativePath, string content)
	{
		var fullPath = Path.Combine(DataDirectory, relativePath.Replace('/', Path.DirectorySeparatorChar));
		Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
		File.WriteAllText(fullPath, content);
	}

	public static string CreateValidProfileJson(string id, string name) =>
		JsonSerializer.Serialize(new
		{
			id,
			name,
			order = 0,
			layoutType = "grid",
			defaultColumns = 5,
			defaultRows = 3,
			defaultBackgroundColor = "#000000",
			folders = new[]
			{
				new
				{
					id = "folder-root",
					name = "Home",
					order = 0,
					isDefault = true,
					parentId = (string?)null,
					backgroundColor = "#000000",
					widgetBorderRadius = 8,
					widgetSpacing = 8,
					createdAt = "2026-12-11T00:00:00Z",
					widgets = Array.Empty<object>(),
				},
			},
		});

	public void Dispose()
	{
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
