using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace DeckSyncVault.Plugin.HostStorage;

/// <summary>
/// Metadata describing a validated Macro Deck 3 host installation and schema baseline.
/// </summary>
public sealed record HostFormatMetadata(
	string HostRootDirectory,
	string LatestMigrationId,
	IReadOnlyList<string> AppliedMigrationIds,
	string? EfProductVersion,
	int ProfileCount,
	DateTimeOffset CheckedAtUtc);

/// <summary>
/// Validates Macro Deck 3 host database migrations and profile JSON schema before reading or snapshotting (INV-5).
/// </summary>
public sealed class HostSchemaGuard
{
	public const string RequiredBaselineMigrationId = "20261127204435_AddDeviceStarterProfilePending";

	public static IReadOnlySet<string> SupportedMigrationIds { get; } = new HashSet<string>(StringComparer.Ordinal)
	{
		"20261017111127_Initial",
		"20261027202147_AddPluginTrustRecordSigner",
		"20261028173445_AddMcpAccessTokens",
		RequiredBaselineMigrationId,
	};

	private readonly TimeProvider _timeProvider;

	public HostSchemaGuard(TimeProvider timeProvider)
	{
		_timeProvider = timeProvider;
	}

	/// <summary>
	/// Validates <c>database.db</c> read-only via <c>__EFMigrationsHistory</c> and checks every profile JSON under
	/// <c>data/profiles/</c>. Aborts with <see cref="HostVersionMismatchException"/> when unrecognized.
	/// </summary>
	public async Task<HostFormatMetadata> ValidateAsync(HostPaths paths, CancellationToken cancellationToken = default)
	{
		cancellationToken.ThrowIfCancellationRequested();

		if (!File.Exists(paths.DatabaseFilePath))
		{
			throw new HostVersionMismatchException(
				$"Host database file '{paths.DatabaseFilePath}' is missing; cannot verify Macro Deck schema version.");
		}

		var (migrationIds, productVersion) = await ReadAndValidateMigrationsAsync(paths.DatabaseFilePath, cancellationToken)
			.ConfigureAwait(false);

		var profileCount = await ValidateProfilesAsync(paths.DataDirectory, cancellationToken)
			.ConfigureAwait(false);

		return new HostFormatMetadata(
			paths.HostRootDirectory,
			migrationIds[^1],
			migrationIds,
			productVersion,
			profileCount,
			_timeProvider.GetUtcNow());
	}

	private static async Task<(IReadOnlyList<string> MigrationIds, string? ProductVersion)> ReadAndValidateMigrationsAsync(
		string databaseFilePath,
		CancellationToken cancellationToken)
	{
		var connectionString = new SqliteConnectionStringBuilder
		{
			DataSource = databaseFilePath,
			Mode = SqliteOpenMode.ReadOnly,
			Pooling = false,
		}.ToString();

		var migrationIds = new List<string>();
		string? productVersion = null;

		try
		{
			await using var connection = new SqliteConnection(connectionString);
			await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

			await using var tableCheck = connection.CreateCommand();
			tableCheck.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = '__EFMigrationsHistory';";
			var tableExists = Convert.ToInt64(
				await tableCheck.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
				CultureInfo.InvariantCulture) > 0;
			if (!tableExists)
			{
				throw new HostVersionMismatchException(
					"Macro Deck database does not contain '__EFMigrationsHistory'; unsupported host format.");
			}

			await using var query = connection.CreateCommand();
			query.CommandText = "SELECT MigrationId, ProductVersion FROM __EFMigrationsHistory ORDER BY MigrationId ASC;";
			await using var reader = await query.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

			while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
			{
				var migrationId = reader.IsDBNull(0) ? string.Empty : reader.GetString(0);
				var rowProductVersion = reader.IsDBNull(1) ? null : reader.GetString(1);

				if (string.IsNullOrWhiteSpace(migrationId) || !SupportedMigrationIds.Contains(migrationId))
				{
					throw new HostVersionMismatchException(
						$"Unrecognized Macro Deck database migration '{migrationId}'. Aborting to protect host state (INV-5).");
				}

				migrationIds.Add(migrationId);
				productVersion = rowProductVersion;
			}
		}
		catch (SqliteException ex)
		{
			throw new HostVersionMismatchException(
				$"Unable to read Macro Deck database schema from '{databaseFilePath}': {ex.Message}",
				ex);
		}

		if (migrationIds.Count == 0 || !migrationIds.Contains(RequiredBaselineMigrationId, StringComparer.Ordinal))
		{
			throw new HostVersionMismatchException(
				$"Macro Deck database is missing required baseline migration '{RequiredBaselineMigrationId}'.");
		}

		return (migrationIds, productVersion);
	}

	private static async Task<int> ValidateProfilesAsync(string dataDirectory, CancellationToken cancellationToken)
	{
		var profilesDirectory = Path.Combine(dataDirectory, "profiles");
		if (!Directory.Exists(profilesDirectory))
		{
			return 0;
		}

		var profileFiles = Directory.GetFiles(profilesDirectory, "*.json", SearchOption.TopDirectoryOnly);
		Array.Sort(profileFiles, StringComparer.Ordinal);

		foreach (var profileFile in profileFiles)
		{
			cancellationToken.ThrowIfCancellationRequested();
			await ValidateSingleProfileAsync(profileFile, cancellationToken).ConfigureAwait(false);
		}

		return profileFiles.Length;
	}

	/// <summary>
	/// Validates a single profile JSON payload in memory against the Macro Deck 3 profile schema (INV-5).
	/// </summary>
	public static async Task ValidateProfileJsonAsync(
		ReadOnlyMemory<byte> jsonBytes,
		string profileFileName,
		CancellationToken cancellationToken = default)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(profileFileName);
		cancellationToken.ThrowIfCancellationRequested();

		using var stream = new MemoryStream(jsonBytes.ToArray(), writable: false);
		await ValidateProfileStreamAsync(stream, profileFileName, cancellationToken).ConfigureAwait(false);
	}

	private static async Task ValidateSingleProfileAsync(string profileFile, CancellationToken cancellationToken)
	{
		await using var stream = new FileStream(profileFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
		await ValidateProfileStreamAsync(stream, profileFile, cancellationToken).ConfigureAwait(false);
	}

	private static async Task ValidateProfileStreamAsync(
		Stream stream,
		string profileFile,
		CancellationToken cancellationToken)
	{
		try
		{
			using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken)
				.ConfigureAwait(false);

			if (document.RootElement.ValueKind != JsonValueKind.Object)
			{
				throw new HostVersionMismatchException(
					$"Profile '{Path.GetFileName(profileFile)}' must be a JSON object.");
			}

			var root = document.RootElement;
			RequireNonEmptyString(root, "id", profileFile);
			RequireString(root, "name", profileFile);
			RequireNonEmptyString(root, "layoutType", profileFile);
			RequirePositiveInt(root, "defaultColumns", profileFile);
			RequirePositiveInt(root, "defaultRows", profileFile);

			if (!root.TryGetProperty("folders", out var folders) || folders.ValueKind != JsonValueKind.Array)
			{
				throw new HostVersionMismatchException(
					$"Profile '{Path.GetFileName(profileFile)}' is missing required array 'folders'.");
			}

			foreach (var folder in folders.EnumerateArray())
			{
				if (folder.ValueKind != JsonValueKind.Object)
				{
					throw new HostVersionMismatchException(
						$"Profile '{Path.GetFileName(profileFile)}' contains a non-object folder entry.");
				}

				RequireNonEmptyString(folder, "id", profileFile);
				RequireString(folder, "name", profileFile);

				if (!folder.TryGetProperty("widgets", out var widgets) || widgets.ValueKind != JsonValueKind.Array)
				{
					throw new HostVersionMismatchException(
						$"Profile '{Path.GetFileName(profileFile)}' contains a folder missing required array 'widgets'.");
				}
			}
		}
		catch (JsonException ex)
		{
			throw new HostVersionMismatchException(
				$"Profile '{Path.GetFileName(profileFile)}' contains invalid JSON: {ex.Message}",
				ex);
		}
	}

	private static void RequireNonEmptyString(JsonElement element, string propertyName, string filePath)
	{
		if (!element.TryGetProperty(propertyName, out var property)
			|| property.ValueKind != JsonValueKind.String
			|| string.IsNullOrWhiteSpace(property.GetString()))
		{
			throw new HostVersionMismatchException(
				$"Profile '{Path.GetFileName(filePath)}' is missing required non-empty string '{propertyName}'.");
		}
	}

	private static void RequireString(JsonElement element, string propertyName, string filePath)
	{
		if (!element.TryGetProperty(propertyName, out var property)
			|| property.ValueKind != JsonValueKind.String)
		{
			throw new HostVersionMismatchException(
				$"Profile '{Path.GetFileName(filePath)}' is missing required string '{propertyName}'.");
		}
	}

	private static void RequirePositiveInt(JsonElement element, string propertyName, string filePath)
	{
		if (!element.TryGetProperty(propertyName, out var property)
			|| property.ValueKind != JsonValueKind.Number
			|| !property.TryGetInt32(out var value)
			|| value <= 0)
		{
			throw new HostVersionMismatchException(
				$"Profile '{Path.GetFileName(filePath)}' is missing positive integer '{propertyName}'.");
		}
	}
}
