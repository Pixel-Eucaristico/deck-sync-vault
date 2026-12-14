using DeckSyncVault.Plugin.HostStorage;
using MacroDeck.Plugin.Hosting;
using Microsoft.Extensions.Options;
using NUnit.Framework;

namespace DeckSyncVault.Plugin.Tests;

[TestFixture]
public sealed class HostPathResolverTests
{
	[Test]
	public void Resolves_plugin_private_subdirectories_under_override_and_env()
	{
		var optDir = Path.Combine(Path.GetTempPath(), "dsv-opt-" + Guid.NewGuid().ToString("N"));
		var envDir = Path.Combine(Path.GetTempPath(), "dsv-env-" + Guid.NewGuid().ToString("N"));

		var optResolver = new HostPathResolver(
			new HostStorageOptions { PluginDataDirectoryOverride = optDir },
			new PluginHostOptions(),
			key => key == HostStorageOptions.PluginDataDirectoryEnvironmentVariable ? envDir : null);

		var envResolver = new HostPathResolver(
			new HostStorageOptions(),
			new PluginHostOptions(),
			key => key == HostStorageOptions.PluginDataDirectoryEnvironmentVariable ? envDir : null);

		Assert.Multiple(() =>
		{
			Assert.That(optResolver.TryResolvePluginDataDirectory(), Is.EqualTo(Path.GetFullPath(optDir)));
			Assert.That(optResolver.ResolveSnapshotRootDirectory(), Is.EqualTo(Path.Combine(Path.GetFullPath(optDir), "snapshots")));
			Assert.That(optResolver.ResolveAuditLogFilePath(), Is.EqualTo(Path.Combine(Path.GetFullPath(optDir), "audit", "sync-audit.jsonl")));
			Assert.That(optResolver.ResolveLanSyncDirectory(), Is.EqualTo(Path.Combine(Path.GetFullPath(optDir), "lan-sync")));
			Assert.That(optResolver.ResolveLanIdentityDirectory(), Is.EqualTo(Path.Combine(Path.GetFullPath(optDir), "lan-identity")));

			Assert.That(envResolver.TryResolvePluginDataDirectory(), Is.EqualTo(Path.GetFullPath(envDir)));
		});
	}

	[Test]
	public void Falls_back_to_self_registering_state_directory_when_data_directory_is_unset()
	{
		var stateDir = Path.Combine(Path.GetTempPath(), "dsv-state-" + Guid.NewGuid().ToString("N"));
		var optionsResolver = new HostPathResolver(
			new HostStorageOptions(),
			new PluginHostOptions { StateDirectory = stateDir },
			_ => null);

		var envResolver = new HostPathResolver(
			new HostStorageOptions(),
			new PluginHostOptions(),
			key => key == HostStorageOptions.PluginStateDirectoryEnvironmentVariable ? stateDir : null);

		Assert.Multiple(() =>
		{
			Assert.That(optionsResolver.TryResolvePluginDataDirectory(), Is.EqualTo(Path.GetFullPath(stateDir)));
			Assert.That(envResolver.TryResolvePluginDataDirectory(), Is.EqualTo(Path.GetFullPath(stateDir)));
		});
	}

	[Test]
	public void Throws_when_plugin_data_directory_is_unconfigured()
	{
		var resolver = new HostPathResolver(
			new HostStorageOptions(),
			new PluginHostOptions(),
			_ => null);

		Assert.Multiple(() =>
		{
			Assert.That(resolver.TryResolvePluginDataDirectory(), Is.Null);
			Assert.Throws<InvalidOperationException>(() => resolver.ResolveSnapshotRootDirectory());
			Assert.Throws<InvalidOperationException>(() => resolver.ResolveAuditLogFilePath());
		});
	}
}
