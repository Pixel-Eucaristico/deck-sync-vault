using DeckSyncVault.Plugin.HostStorage;
using MacroDeck.Plugin.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;
using NUnit.Framework;

namespace DeckSyncVault.Plugin.Tests;

[TestFixture]
public sealed class HostSchemaGuardTests
{
	[Test]
	public async Task Passes_with_supported_3_1_2_migrations_and_valid_profile_json()
	{
		using var fixture = new MacroDeckFixtureBuilder()
			.WithStandardLayout()
			.WithSupported312Migrations();

		var guard = new HostSchemaGuard(TimeProvider.System);
		var paths = ResolveFixturePaths(fixture);

		var metadata = await guard.ValidateAsync(paths);

		Assert.That(metadata.LatestMigrationId, Is.EqualTo(HostSchemaGuard.RequiredBaselineMigrationId));
		Assert.That(metadata.EfProductVersion, Is.EqualTo("10.0.13"));
		Assert.That(metadata.ProfileCount, Is.EqualTo(1));
		Assert.That(metadata.AppliedMigrationIds, Has.Count.EqualTo(4));
	}

	[Test]
	public void Throws_HostVersionMismatchException_when_database_missing()
	{
		using var fixture = new MacroDeckFixtureBuilder()
			.WithStandardLayout();

		var guard = new HostSchemaGuard(TimeProvider.System);
		var paths = ResolveFixturePaths(fixture);

		Assert.ThrowsAsync<HostVersionMismatchException>(() => guard.ValidateAsync(paths));
	}

	[Test]
	public void Throws_HostVersionMismatchException_when_ef_migrations_table_missing()
	{
		using var fixture = new MacroDeckFixtureBuilder()
			.WithStandardLayout();

		using (var connection = new SqliteConnection($"Data Source={fixture.DatabaseFilePath};Pooling=false"))
		{
			connection.Open();
			using var cmd = connection.CreateCommand();
			cmd.CommandText = "CREATE TABLE other_table (Id TEXT PRIMARY KEY);";
			cmd.ExecuteNonQuery();
		}

		var guard = new HostSchemaGuard(TimeProvider.System);
		var paths = ResolveFixturePaths(fixture);

		Assert.ThrowsAsync<HostVersionMismatchException>(() => guard.ValidateAsync(paths));
	}

	[Test]
	public void Throws_HostVersionMismatchException_when_unrecognized_migration_present()
	{
		using var fixture = new MacroDeckFixtureBuilder()
			.WithStandardLayout()
			.WithSupported312Migrations()
			.WithDatabaseMigrations("20270101000000_UnknownFutureSchema");

		var guard = new HostSchemaGuard(TimeProvider.System);
		var paths = ResolveFixturePaths(fixture);

		var ex = Assert.ThrowsAsync<HostVersionMismatchException>(() => guard.ValidateAsync(paths));
		Assert.That(ex!.Message, Does.Contain("20270101000000_UnknownFutureSchema"));
	}

	[Test]
	public void Throws_HostVersionMismatchException_when_baseline_migration_missing()
	{
		using var fixture = new MacroDeckFixtureBuilder()
			.WithStandardLayout()
			.WithDatabaseMigrations("20261017111127_Initial");

		var guard = new HostSchemaGuard(TimeProvider.System);
		var paths = ResolveFixturePaths(fixture);

		Assert.ThrowsAsync<HostVersionMismatchException>(() => guard.ValidateAsync(paths));
	}

	[Test]
	public void Throws_HostVersionMismatchException_when_profile_json_malformed_or_missing_keys()
	{
		using var fixture = new MacroDeckFixtureBuilder()
			.WithStandardLayout()
			.WithSupported312Migrations();

		fixture.WriteFileUnderData("profiles/broken.json", """{"id":"broken","name":"Broken"}""");

		var guard = new HostSchemaGuard(TimeProvider.System);
		var paths = ResolveFixturePaths(fixture);

		Assert.ThrowsAsync<HostVersionMismatchException>(() => guard.ValidateAsync(paths));
	}

	private static HostPaths ResolveFixturePaths(MacroDeckFixtureBuilder fixture)
	{
		var resolver = new HostPathResolver(
			Options.Create(new HostStorageOptions
			{
				HostDataDirectoryOverride = fixture.HostRootDirectory,
				PluginDataDirectoryOverride = fixture.PluginDataDirectory,
			}),
			Options.Create(new PluginHostOptions()));

		return resolver.ResolveAndValidateHostPaths();
	}
}
