using DeckSyncVault.Plugin.HostStorage;
using DeckSyncVault.Plugin.Integration;
using MacroDeck.Plugin.Protocol.Capabilities.Issues;
using MacroDeck.Plugin.Testing;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;

namespace DeckSyncVault.Plugin.Tests;

[TestFixture]
public sealed class PluginIntegrationTests
{
	private static PluginTestHarness CreateHarness(
		MacroDeckFixtureBuilder fixture,
		bool configureLocalApi = true)
	{
		var harness = PluginTestHarness.Create(builder =>
		{
			builder
				.UseLocalization(Strings.LocalizationCatalog)
				.RegisterIntegration<PluginIntegration>();

			builder.Services.AddDeckSyncVaultHostStorage(opts =>
			{
				opts.PluginDataDirectoryOverride = fixture.PluginDataDirectory;
			});

			builder.Services.AddSingleton<IHttpClientFactory>(new RoutingHttpClientFactory(fixture.McpServer));
		});

		if (configureLocalApi)
		{
			FakeMacroDeckMcpServer.SeedLocalApiConfig(harness);
		}

		return harness;
	}

	[Test]
	public async Task Initializes_gracefully_and_surfaces_issue_when_local_api_is_not_configured()
	{
		using var fixture = new MacroDeckFixtureBuilder().WithStandardDeck();
		await using var harness = CreateHarness(fixture, configureLocalApi: false);

		await harness.InitializeIntegrationsAsync();

		var issuesOutcome = await harness.Issues.GetIssuesAsync();
		Assert.That(issuesOutcome.Succeeded, Is.True);
		var issueList = issuesOutcome.DataAs<IssueListResult>();
		Assert.That(issueList, Is.Not.Null);
		Assert.That(issueList!.Issues, Has.Count.EqualTo(1));
		Assert.That(issueList.Issues[0].Id, Is.EqualTo(PluginIntegration.LocalApiNotConfiguredIssueId));

		// Configuring local API and resolving clears the issue cleanly.
		harness.Services.GetRequiredService<LocalMcpCredentials>().Update(FakeMacroDeckMcpServer.CreateDefaultCredentials());
		var resolved = await harness.Issues.ResolveAsync(new IssueResolveArguments { IssueId = PluginIntegration.LocalApiNotConfiguredIssueId });
		Assert.That(resolved.DataAs<IssueResolveResult>()!.Success, Is.True);

		var afterResolve = (await harness.Issues.GetIssuesAsync()).DataAs<IssueListResult>()!;
		Assert.That(afterResolve.Issues, Is.Empty);
	}

	[Test]
	public async Task Surfaces_unavailable_issue_when_local_api_endpoint_is_unreachable()
	{
		using var fixture = new MacroDeckFixtureBuilder().WithStandardDeck();
		fixture.McpServer.SimulateUnavailable = true;

		await using var harness = CreateHarness(fixture, configureLocalApi: true);
		await harness.InitializeIntegrationsAsync();

		var issues = (await harness.Issues.GetIssuesAsync()).DataAs<IssueListResult>()!.Issues;
		Assert.That(issues.Select(static i => i.Id), Does.Contain(PluginIntegration.LocalApiUnavailableIssueId));

		var snapOutcome = await harness.Actions.ExecuteAsync("create-pre-change-snapshot");
		Assert.That(snapOutcome.Succeeded, Is.False);
	}

	[Test]
	public async Task Create_pre_change_snapshot_action_succeeds_for_valid_local_api()
	{
		using var fixture = new MacroDeckFixtureBuilder().WithStandardDeck();
		await using var harness = CreateHarness(fixture);

		await harness.InitializeIntegrationsAsync();

		var issuesOutcome = await harness.Issues.GetIssuesAsync();
		Assert.That(issuesOutcome.DataAs<IssueListResult>()!.Issues, Is.Empty);

		var outcome = await harness.Actions.ExecuteAsync(
			"create-pre-change-snapshot",
			new Dictionary<string, object?> { ["reason"] = "Integration test" });

		Assert.That(outcome.Succeeded, Is.True);

		var store = harness.Services.GetRequiredService<PreChangeSnapshotStore>();
		Assert.That(store.ListSnapshotDirectories(), Has.Count.EqualTo(1));
	}

	[Test]
	public async Task Create_pre_change_snapshot_action_fails_explicitly_when_api_contract_version_mismatches()
	{
		using var fixture = new MacroDeckFixtureBuilder().WithStandardDeck();
		fixture.McpServer.ContractVersion = "macrodeck-mcp/2";

		await using var harness = CreateHarness(fixture);
		await harness.InitializeIntegrationsAsync();

		var issuesOutcome = await harness.Issues.GetIssuesAsync();
		var issueList = issuesOutcome.DataAs<IssueListResult>()!;
		Assert.That(issueList.Issues, Has.Count.EqualTo(1));
		Assert.That(issueList.Issues[0].Id, Is.EqualTo(PluginIntegration.HostVersionMismatchIssueId));

		var outcome = await harness.Actions.ExecuteAsync(
			"create-pre-change-snapshot",
			new Dictionary<string, object?>());

		Assert.That(outcome.Succeeded, Is.False);
		Assert.That(outcome.Error, Is.Not.Null);

		var store = harness.Services.GetRequiredService<PreChangeSnapshotStore>();
		Assert.That(store.ListSnapshotDirectories(), Is.Empty);
	}

	[Test]
	public async Task Apply_test_button_action_is_completely_removed()
	{
		using var fixture = new MacroDeckFixtureBuilder().WithStandardDeck();
		await using var harness = CreateHarness(fixture);
		await harness.InitializeIntegrationsAsync();

		var integration = harness.Services.GetRequiredService<PluginIntegration>();
		Assert.That(integration.Actions.Any(static a => string.Equals(a.Id, "apply-test-button", StringComparison.OrdinalIgnoreCase)), Is.False);
	}

	[Test]
	public async Task Create_pre_change_snapshot_surfaces_audit_log_failure_and_clears_issue_on_subsequent_success()
	{
		using var fixture = new MacroDeckFixtureBuilder().WithStandardDeck();

		var blockingAuditFile = Path.Combine(fixture.PluginDataDirectory, "audit");
		await File.WriteAllTextAsync(blockingAuditFile, "blocked");

		await using var harness = CreateHarness(fixture);
		await harness.InitializeIntegrationsAsync();

		var failedOutcome = await harness.Actions.ExecuteAsync(
			"create-pre-change-snapshot",
			new Dictionary<string, object?> { ["reason"] = "audit-blocked" });

		Assert.That(failedOutcome.Succeeded, Is.False);
		var issuesAfterFail = (await harness.Issues.GetIssuesAsync()).DataAs<IssueListResult>()!.Issues;
		Assert.That(issuesAfterFail.Select(static i => i.Id), Does.Contain(PluginIntegration.AuditLogFailedIssueId));

		File.Delete(blockingAuditFile);

		var succeededOutcome = await harness.Actions.ExecuteAsync(
			"create-pre-change-snapshot",
			new Dictionary<string, object?> { ["reason"] = "audit-recovered" });

		Assert.That(succeededOutcome.Succeeded, Is.True);
		var issuesAfterSuccess = (await harness.Issues.GetIssuesAsync()).DataAs<IssueListResult>()!.Issues;
		Assert.That(issuesAfterSuccess.Select(static i => i.Id), Does.Not.Contain(PluginIntegration.AuditLogFailedIssueId));
	}
}

[TestFixture]
public sealed class LocalizationTests
{
	[Test]
	public void The_catalog_is_scoped_to_the_plugin_id()
	{
		Assert.That(Strings.LocalizationCatalog.Scope, Is.EqualTo("plugin:com.willianquintino.deck-sync-vault"));
	}

	[Test]
	public void English_and_portuguese_have_exact_key_parity_and_exclude_apply_test_button()
	{
		Assert.That(Strings.LocalizationCatalog.DefaultCulture, Is.EqualTo("en"));
		Assert.That(Strings.LocalizationCatalog.Cultures, Does.Contain("en"));
		Assert.That(Strings.LocalizationCatalog.Cultures, Does.Contain("pt-BR"));

		var enKeys = Strings.LocalizationCatalog.KeysOf("en").OrderBy(static k => k, StringComparer.Ordinal).ToArray();
		var ptKeys = Strings.LocalizationCatalog.KeysOf("pt-BR").OrderBy(static k => k, StringComparer.Ordinal).ToArray();

		Assert.Multiple(() =>
		{
			Assert.That(enKeys, Is.Not.Empty);
			Assert.That(ptKeys, Is.EqualTo(enKeys));
			Assert.That(enKeys, Does.Contain("Actions.CreateSnapshot.Name"));
			Assert.That(enKeys, Does.Contain("Notifications.DestructiveSyncConfirm.Title"));
			Assert.That(enKeys.Any(static k => k.Contains("ApplyTestButton", StringComparison.OrdinalIgnoreCase)), Is.False);
		});

		foreach (var key in enKeys)
		{
			Assert.That(Strings.LocalizationCatalog.TryGetTemplate("en", key, out var enText), Is.True);
			Assert.That(enText, Is.Not.Empty);
			Assert.That(enText, Does.Not.Contain("\u2014"), $"Em dash found in EN key '{key}'.");

			Assert.That(Strings.LocalizationCatalog.TryGetTemplate("pt-BR", key, out var ptText), Is.True);
			Assert.That(ptText, Is.Not.Empty);
			Assert.That(ptText, Does.Not.Contain("\u2014"), $"Em dash found in PT-BR key '{key}'.");
		}
	}
}
