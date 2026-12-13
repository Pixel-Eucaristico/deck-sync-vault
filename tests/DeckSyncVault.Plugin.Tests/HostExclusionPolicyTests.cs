using System.Diagnostics;
using DeckSyncVault.Plugin.HostStorage;
using NUnit.Framework;

namespace DeckSyncVault.Plugin.Tests;

[TestFixture]
public sealed class HostExclusionPolicyTests
{
	private static readonly string[] ExpectedSyncablePaths =
	[
		"automations/morning-routine.json",
		"fonts/custom-font.ttf",
		"icons/packs/0199b6f2-7c1e-7a3d-9e51-5f0c2a8d4b61/icons/sample/128.webp",
		"icons/packs/0199b6f2-7c1e-7a3d-9e51-5f0c2a8d4b61/pack.json",
		"integration-data/app.macro-deck.system/system-audio-devices.json",
		"profiles/78431ebb-0ebd-4767-86ca-3ba89997f6b0.json",
		"scripts/toggle-mic.json",
	];

	[Test]
	public void Enumerates_syncable_entities_and_excludes_secrets_and_identity_dirs()
	{
		using var fixture = new MacroDeckFixtureBuilder()
			.WithStandardLayout(includeSecretsAndExcluded: true);

		var files = HostExclusionPolicy.EnumerateSyncableFiles(fixture.DataDirectory);
		var relativePaths = files.Select(static f => f.RelativePathUnderData).ToArray();

		Assert.That(relativePaths, Is.EquivalentTo(ExpectedSyncablePaths));
	}

	[Test]
	public void EnumerateSyncableFiles_skips_reparse_and_symlink_directories_under_data()
	{
		using var fixture = new MacroDeckFixtureBuilder()
			.WithStandardLayout(includeSecretsAndExcluded: false);

		var externalDir = Path.Combine(fixture.RootDirectory, "ExternalSecrets");
		Directory.CreateDirectory(externalDir);
		File.WriteAllText(Path.Combine(externalDir, "secret.json"), """{"token":"should-never-escape"}""");

		var linkPath = Path.Combine(fixture.DataDirectory, "profiles", "linked-dir");
		CreateDirectoryLink(linkPath, externalDir);

		try
		{
			var files = HostExclusionPolicy.EnumerateSyncableFiles(fixture.DataDirectory);
			var relativePaths = files.Select(static f => f.RelativePathUnderData).ToArray();

			Assert.That(relativePaths, Is.EquivalentTo(ExpectedSyncablePaths));
			Assert.That(relativePaths, Has.None.Contains("linked-dir"));
			Assert.That(relativePaths, Has.None.Contains("secret.json"));
		}
		finally
		{
			if (Directory.Exists(linkPath))
			{
				Directory.Delete(linkPath, recursive: false);
			}
		}
	}

	[TestCase("data/profiles/main.json", false)]
	[TestCase("./data/profiles/main.json", false)]
	[TestCase("data/automations/rule.json", false)]
	[TestCase("data/icons/packs/p1/pack.json", false)]
	[TestCase("data/profiles/.hidden.json", false)]
	[TestCase("data/scripts/.env", false)]
	[TestCase("/data/profiles/main.json", true)]
	[TestCase("../data/profiles/main.json", true)]
	[TestCase("../profiles/main.json", true)]
	[TestCase("data/icons/staging/temp.webp", true)]
	[TestCase("data/profiles/secret-approvals/backfilled/item.json", true)]
	[TestCase("data/automations/secret-approvals/item.json", true)]
	[TestCase("data/scripts/secret-approvals/item.json", true)]
	[TestCase("keys/identity.pem", true)]
	[TestCase("companion-app/pairings.json", true)]
	[TestCase("config/settings.json", true)]
	[TestCase("logs/host.log", true)]
	[TestCase("backups/backup.zip", true)]
	[TestCase("database.db", true)]
	[TestCase("data/../keys/identity.pem", true)]
	public void Evaluates_archive_entry_exclusions_strictly(string archivePath, bool expectedExcluded)
	{
		Assert.That(HostExclusionPolicy.IsExcludedArchiveEntry(archivePath), Is.EqualTo(expectedExcluded));
	}

	[TestCase("../data/profiles/main.json", false)]
	[TestCase("/data/profiles/main.json", false)]
	[TestCase("../profiles/main.json", false)]
	[TestCase("./profiles/.hidden.json", true)]
	[TestCase("profiles/.hidden.json", true)]
	[TestCase("scripts/.env", true)]
	public void Validates_syncable_relative_paths_without_stripping_dots_or_leading_slashes(
		string relativePath,
		bool expectedAllowed)
	{
		Assert.That(HostExclusionPolicy.IsSyncableDataRelativePath(relativePath), Is.EqualTo(expectedAllowed));
	}

	[Test]
	public void Preserves_dot_prefixed_filenames_when_normalizing()
	{
		Assert.That(HostExclusionPolicy.NormalizeRelativePath("./scripts/.env"), Is.EqualTo("scripts/.env"));
		Assert.That(HostExclusionPolicy.NormalizeRelativePath(".env"), Is.EqualTo(".env"));
		Assert.That(HostExclusionPolicy.NormalizeRelativePath("../data/profiles/main.json"), Is.EqualTo("../data/profiles/main.json"));
		Assert.That(HostExclusionPolicy.NormalizeRelativePath("/data/profiles/main.json"), Is.EqualTo("/data/profiles/main.json"));
	}

	[TestCase("data/scripts/helper.py", true)]
	[TestCase("data/scripts/run.bat", true)]
	[TestCase("data/scripts/run.cmd", true)]
	[TestCase("data/scripts/.env", true)]
	[TestCase("data/scripts/.env.local", true)]
	[TestCase("data/integration-data/settings.ini", true)]
	[TestCase("data/integration-data/settings.toml", true)]
	[TestCase("data/scripts/module.psm1", true)]
	[TestCase("data/integration-data/app.conf", true)]
	[TestCase("data/integration-data/app.cfg", true)]
	[TestCase("data/icons/packs/p1/128.webp", false)]
	public void Recognizes_text_inspectable_extensions_and_dotenv_files(string path, bool expectedInspectable)
	{
		Assert.That(HostExclusionPolicy.IsTextInspectableFile(path), Is.EqualTo(expectedInspectable));
	}

	[Test]
	public void Detects_synthetic_private_key_without_flagging_normal_profile_json()
	{
		var profileJson = MacroDeckFixtureBuilder.CreateValidProfileJson("p1", "Main");
		var pemContent = string.Concat("-----", "BEGIN PRIVATE KEY-----\nTESTDATA\n-----", "END PRIVATE KEY-----");

		Assert.That(HostExclusionPolicy.ContainsSensitiveContent(profileJson), Is.False);
		Assert.That(HostExclusionPolicy.ContainsSensitiveContent(pemContent), Is.True);
	}

	private static void CreateDirectoryLink(string linkPath, string targetPath)
	{
		try
		{
			Directory.CreateSymbolicLink(linkPath, targetPath);
		}
		catch (Exception ex) when (OperatingSystem.IsWindows() && (ex is IOException or UnauthorizedAccessException))
		{
			using var process = Process.Start(new ProcessStartInfo
			{
				FileName = "cmd.exe",
				Arguments = $"/c mklink /J \"{linkPath}\" \"{targetPath}\"",
				UseShellExecute = false,
				CreateNoWindow = true,
			})!;
			process.WaitForExit();
			Assert.That(process.ExitCode, Is.EqualTo(0), "Failed to create NTFS directory junction for test.");
		}
	}
}
