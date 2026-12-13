using System.Runtime.InteropServices;
using DeckSyncVault.Plugin.HostStorage;
using MacroDeck.Plugin.Hosting;
using Microsoft.Extensions.Options;
using NUnit.Framework;

namespace DeckSyncVault.Plugin.Tests;

[TestFixture]
public sealed class HostPathResolverTests
{
	[Test]
	public void Resolves_windows_default_appdata_path()
	{
		var resolved = HostPathResolver.ResolveDefaultHostRoot(
			OSPlatform.Windows,
			_ => null,
			folder => folder == Environment.SpecialFolder.ApplicationData ? @"C:\Users\alice\AppData\Roaming" : string.Empty);

		Assert.That(resolved, Is.EqualTo(Path.Combine(@"C:\Users\alice\AppData\Roaming", "MacroDeck")));
	}

	[Test]
	public void Resolves_macos_default_application_support_path()
	{
		var resolved = HostPathResolver.ResolveDefaultHostRoot(
			OSPlatform.OSX,
			_ => null,
			folder => folder == Environment.SpecialFolder.UserProfile ? "/Users/alice" : string.Empty);

		Assert.That(resolved, Is.EqualTo(Path.Combine("/Users/alice", "Library", "Application Support", "MacroDeck")));
	}

	[Test]
	public void Resolves_linux_xdg_data_home_and_fallback_local_share_paths()
	{
		var withXdg = HostPathResolver.ResolveDefaultHostRoot(
			OSPlatform.Linux,
			key => key == "XDG_DATA_HOME" ? "/home/alice/.xdg-data" : null,
			folder => folder == Environment.SpecialFolder.UserProfile ? "/home/alice" : string.Empty);

		var withoutXdg = HostPathResolver.ResolveDefaultHostRoot(
			OSPlatform.Linux,
			_ => null,
			folder => folder == Environment.SpecialFolder.UserProfile ? "/home/alice" : string.Empty);

		Assert.That(withXdg, Is.EqualTo(Path.Combine("/home/alice/.xdg-data", "MacroDeck")));
		Assert.That(withoutXdg, Is.EqualTo(Path.Combine("/home/alice", ".local", "share", "MacroDeck")));
	}

	[Test]
	public void Prefers_explicit_override_then_environment_variable()
	{
		var envDir = Path.Combine(Path.GetTempPath(), "env-macrodeck");
		var optDir = Path.Combine(Path.GetTempPath(), "opt-macrodeck");

		var envResolver = new HostPathResolver(
			new HostStorageOptions(),
			new PluginHostOptions(),
			key => key == HostStorageOptions.HostDataDirectoryEnvironmentVariable ? envDir : null,
			_ => string.Empty);

		var optResolver = new HostPathResolver(
			new HostStorageOptions { HostDataDirectoryOverride = optDir },
			new PluginHostOptions(),
			key => key == HostStorageOptions.HostDataDirectoryEnvironmentVariable ? envDir : null,
			_ => string.Empty);

		Assert.That(envResolver.ResolveHostRootPath(OSPlatform.Windows), Is.EqualTo(Path.GetFullPath(envDir)));
		Assert.That(optResolver.ResolveHostRootPath(OSPlatform.Windows), Is.EqualTo(Path.GetFullPath(optDir)));
	}

	[Test]
	public void Throws_HostDataNotFoundException_when_host_root_or_data_folder_missing()
	{
		var missingPath = Path.Combine(Path.GetTempPath(), "missing-macrodeck-" + Guid.NewGuid().ToString("N"));
		var resolver = new HostPathResolver(
			Options.Create(new HostStorageOptions { HostDataDirectoryOverride = missingPath }),
			Options.Create(new PluginHostOptions()));

		Assert.Throws<HostDataNotFoundException>(() => resolver.ResolveAndValidateHostPaths());
	}

	[Test]
	public void Falls_back_to_self_registering_state_directory_when_data_directory_is_unset()
	{
		var stateDir = Path.Combine(Path.GetTempPath(), "dsv-state-" + Guid.NewGuid().ToString("N"));
		var optionsResolver = new HostPathResolver(
			new HostStorageOptions(),
			new PluginHostOptions { StateDirectory = stateDir },
			_ => null,
			_ => string.Empty);

		var envResolver = new HostPathResolver(
			new HostStorageOptions(),
			new PluginHostOptions(),
			key => key == HostStorageOptions.PluginStateDirectoryEnvironmentVariable ? stateDir : null,
			_ => string.Empty);

		Assert.Multiple(() =>
		{
			Assert.That(optionsResolver.TryResolvePluginDataDirectory(), Is.EqualTo(Path.GetFullPath(stateDir)));
			Assert.That(envResolver.TryResolvePluginDataDirectory(), Is.EqualTo(Path.GetFullPath(stateDir)));
		});
	}
}
