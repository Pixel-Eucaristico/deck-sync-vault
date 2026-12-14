using DeckSyncVault.Plugin.HostStorage;
using NUnit.Framework;

namespace DeckSyncVault.Plugin.Tests;

[TestFixture]
public sealed class HostExclusionPolicyTests
{
	[TestCase("data/profiles/main.json", false)]
	[TestCase("./data/profiles/main.json", false)]
	[TestCase("data/automations/rule.json", false)]
	[TestCase("data/scripts/toggle.json", false)]
	[TestCase("data/variables/stream_mode.json", false)]
	[TestCase("data/integration-data/other.plugin/state.json", true)]
	[TestCase("data/fonts/custom.ttf", true)]
	[TestCase("data/icons/packs/p1/pack.json", true)]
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
	[TestCase("integration-data/app.macro-deck.system/settings.json", false)]
	[TestCase("profiles/main.json", true)]
	[TestCase("scripts/toggle.json", true)]
	[TestCase("automations/morning.json", true)]
	[TestCase("variables/mode.json", true)]
	[TestCase("./profiles/.hidden.json", true)]
	public void Validates_syncable_relative_paths_excluding_integration_data_and_traversal(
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
	[TestCase("data/variables/mode.json", true)]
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

		Assert.Multiple(() =>
		{
			Assert.That(HostExclusionPolicy.ContainsPotentialSecret(profileJson), Is.False);
			Assert.That(HostExclusionPolicy.ContainsPotentialSecret(pemContent), Is.True);
			Assert.That(HostExclusionPolicy.ContainsSensitiveContent(pemContent), Is.True);
		});
	}
}
