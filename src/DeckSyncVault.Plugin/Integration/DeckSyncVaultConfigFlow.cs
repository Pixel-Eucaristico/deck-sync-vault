using DeckSyncVault.Plugin.Backups;
using DeckSyncVault.Plugin.LanSync;
using MacroDeck.Sdk.Actions;
using MacroDeck.Sdk.ConfigFlow;

namespace DeckSyncVault.Plugin.Integration;

/// <summary>
/// Multi-target config flow router allowing the owner to configure private GitHub Backup (E02),
/// Google Drive OAuth PKCE Backup (E03), and Direct LAN Peer Sync (E04) as separate host-managed entries.
/// </summary>
public sealed class DeckSyncVaultConfigFlow : IConfigFlow
{
	public const string SelectTargetStepId = "select-target";
	public const string TargetTypeField = "targetType";

	private readonly GitHubBackupConfigFlow _gitHubFlow;
	private readonly GoogleDriveBackupConfigFlow _googleDriveFlow;
	private readonly LanPeerConfigFlow _lanPeerFlow;

	public DeckSyncVaultConfigFlow(
		GitHubBackupStoreProvider gitHubProvider,
		GitHubBackupCredentials gitHubCredentials,
		GoogleDriveBackupStoreProvider driveProvider,
		GoogleDriveBackupCredentials driveCredentials,
		PeerIdentityStore peerIdentityStore,
		LanPeerCredentials lanPeerCredentials,
		LanPeerDiscoveryService? discoveryService = null)
	{
		_gitHubFlow = new GitHubBackupConfigFlow(gitHubProvider, gitHubCredentials);
		_googleDriveFlow = new GoogleDriveBackupConfigFlow(driveProvider, driveCredentials);
		_lanPeerFlow = new LanPeerConfigFlow(peerIdentityStore, lanPeerCredentials, discoveryService);
	}

	public Task<ConfigFlowResult> StartAsync(IConfigFlowContext context, CancellationToken cancellationToken)
	{
		var entryTitle = (context as IConfigFlowEntryContext)?.EntryTitle;
		if (!string.IsNullOrWhiteSpace(entryTitle))
		{
			if (entryTitle.StartsWith("Google Drive", StringComparison.OrdinalIgnoreCase))
			{
				return _googleDriveFlow.StartAsync(context, cancellationToken);
			}

			if (entryTitle.StartsWith("LAN Peer", StringComparison.OrdinalIgnoreCase))
			{
				return _lanPeerFlow.StartAsync(context, cancellationToken);
			}

			if (entryTitle.StartsWith("GitHub", StringComparison.OrdinalIgnoreCase))
			{
				return _gitHubFlow.StartAsync(context, cancellationToken);
			}
		}

		return Task.FromResult(ConfigFlowResult.Step(BuildSelectTargetStep()));
	}

	public Task<ConfigFlowResult> SubmitAsync(
		string stepId,
		IReadOnlyDictionary<string, object?> input,
		IConfigFlowContext context,
		CancellationToken cancellationToken)
	{
		if (string.Equals(stepId, SelectTargetStepId, StringComparison.Ordinal))
		{
			var target = input.TryGetValue(TargetTypeField, out var val) ? val?.ToString() : null;
			if (string.Equals(target, GoogleDriveBackupStoreProvider.GoogleDriveProviderId, StringComparison.OrdinalIgnoreCase))
			{
				return _googleDriveFlow.StartAsync(context, cancellationToken);
			}

			if (string.Equals(target, LanPeerConfigFlow.TargetTypeValue, StringComparison.OrdinalIgnoreCase))
			{
				return _lanPeerFlow.StartAsync(context, cancellationToken);
			}

			return _gitHubFlow.StartAsync(context, cancellationToken);
		}

		if (string.Equals(stepId, GitHubBackupConfigFlow.StepId, StringComparison.Ordinal))
		{
			return _gitHubFlow.SubmitAsync(stepId, input, context, cancellationToken);
		}

		if (string.Equals(stepId, GoogleDriveBackupConfigFlow.SetupStepId, StringComparison.Ordinal)
			|| string.Equals(stepId, GoogleDriveBackupConfigFlow.AuthorizeStepId, StringComparison.Ordinal))
		{
			return _googleDriveFlow.SubmitAsync(stepId, input, context, cancellationToken);
		}

		if (string.Equals(stepId, LanPeerConfigFlow.StepId, StringComparison.Ordinal))
		{
			return _lanPeerFlow.SubmitAsync(stepId, input, context, cancellationToken);
		}

		return Task.FromResult(ConfigFlowResult.Error(BuildSelectTargetStep(), Strings.Setup.GitHub.Errors.UnknownStep()));
	}

	private static ConfigFlowStep BuildSelectTargetStep() => new()
	{
		StepId = SelectTargetStepId,
		Title = Strings.Setup.Target.Title(),
		Description = Strings.Setup.Target.Description(),
		Fields =
		[
			ActionParameter.Choice(
				TargetTypeField,
				[
					new ActionParameterOption
					{
						Value = GitHubBackupStoreProvider.GitHubProviderId,
						Label = Strings.Setup.Target.GitHub(),
					},
					new ActionParameterOption
					{
						Value = GoogleDriveBackupStoreProvider.GoogleDriveProviderId,
						Label = Strings.Setup.Target.GoogleDrive(),
					},
					new ActionParameterOption
					{
						Value = LanPeerConfigFlow.TargetTypeValue,
						Label = Strings.Setup.Target.LanPeer(),
					},
				],
				label: Strings.Setup.Target.FieldLabel(),
				defaultValue: GitHubBackupStoreProvider.GitHubProviderId,
				required: true),
		],
	};
}
