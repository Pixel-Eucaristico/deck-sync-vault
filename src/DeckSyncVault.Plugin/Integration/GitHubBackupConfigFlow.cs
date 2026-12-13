using DeckSyncVault.Plugin.Backups;
using DeckSyncVault.Plugin.Snapshots;
using MacroDeck.Localization;
using MacroDeck.Sdk.Actions;
using MacroDeck.Sdk.ConfigFlow;

namespace DeckSyncVault.Plugin.Integration;

/// <summary>
/// Host-managed <see cref="IConfigFlow"/> collecting private GitHub repository settings,
/// personal access token, and owner recovery key stored strictly as host secrets (E02-REQ-04, AD-6, INV-4).
/// </summary>
public sealed class GitHubBackupConfigFlow : IConfigFlow
{
	public const string StepId = "github-backup";
	public const string RepositoryField = "repository";
	public const string BranchField = "branch";
	public const string PersonalAccessTokenField = "personalAccessToken";
	public const string OwnerRecoveryKeyField = "ownerRecoveryKey";
	public const string PathPrefixField = "pathPrefix";
	public const string OriginHostIdField = "originHostId";

	private readonly GitHubBackupStoreProvider _provider;
	private readonly GitHubBackupCredentials _existingCredentials;

	public GitHubBackupConfigFlow(
		GitHubBackupStoreProvider provider,
		GitHubBackupCredentials existingCredentials)
	{
		_provider = provider ?? throw new ArgumentNullException(nameof(provider));
		_existingCredentials = existingCredentials ?? throw new ArgumentNullException(nameof(existingCredentials));
	}

	public Task<ConfigFlowResult> StartAsync(IConfigFlowContext context, CancellationToken cancellationToken)
	{
		var isReconfigure = IsReconfigure(context);
		return Task.FromResult(ConfigFlowResult.Step(BuildStep(isReconfigure)));
	}

	public async Task<ConfigFlowResult> SubmitAsync(
		string stepId,
		IReadOnlyDictionary<string, object?> input,
		IConfigFlowContext context,
		CancellationToken cancellationToken)
	{
		var isReconfigure = IsReconfigure(context);
		if (!string.Equals(stepId, StepId, StringComparison.Ordinal))
		{
			return ConfigFlowResult.Error(BuildStep(isReconfigure), Strings.Setup.GitHub.Errors.UnknownStep());
		}

		var rawRepository = ReadString(input, RepositoryField);
		if (!GitHubBackupCredentials.TryParseOwnerRepository(rawRepository, out var owner, out var repository))
		{
			return FieldError(isReconfigure, RepositoryField, Strings.Setup.GitHub.Errors.InvalidRepository());
		}

		var rawBranch = ReadString(input, BranchField);
		if (!GitHubBackupCredentials.TryNormalizeBranch(rawBranch, out var branch))
		{
			return FieldError(isReconfigure, BranchField, Strings.Setup.GitHub.Errors.InvalidBranch());
		}

		var rawPathPrefix = ReadString(input, PathPrefixField);
		if (!GitHubBackupCredentials.TryNormalizePathPrefix(rawPathPrefix, out var pathPrefix))
		{
			return FieldError(isReconfigure, PathPrefixField, Strings.Setup.GitHub.Errors.InvalidPathPrefix());
		}

		var originHostId = GitHubBackupCredentials.ResolveOriginHostId(ReadString(input, OriginHostIdField));

		var submittedToken = ReadString(input, PersonalAccessTokenField)?.Trim();
		string tokenToVerify;
		string? newToken = null;
		if (!string.IsNullOrWhiteSpace(submittedToken))
		{
			tokenToVerify = submittedToken;
			newToken = submittedToken;
		}
		else if (isReconfigure && !string.IsNullOrWhiteSpace(_existingCredentials.Current?.PersonalAccessToken))
		{
			tokenToVerify = _existingCredentials.Current.PersonalAccessToken;
		}
		else
		{
			return FieldError(isReconfigure, PersonalAccessTokenField, Strings.Setup.GitHub.Errors.TokenRequired());
		}

		var submittedRecoveryKey = ReadString(input, OwnerRecoveryKeyField)?.Trim();
		string recoveryKeyToVerify;
		string? newRecoveryKey = null;
		if (!string.IsNullOrWhiteSpace(submittedRecoveryKey))
		{
			if (submittedRecoveryKey.Length < SnapshotEnvelopeCipher.MinRecoveryKeyLength)
			{
				return FieldError(isReconfigure, OwnerRecoveryKeyField, Strings.Setup.GitHub.Errors.RecoveryKeyTooShort());
			}

			recoveryKeyToVerify = submittedRecoveryKey;
			newRecoveryKey = submittedRecoveryKey;
		}
		else if (isReconfigure && !string.IsNullOrWhiteSpace(_existingCredentials.Current?.OwnerRecoveryKey))
		{
			recoveryKeyToVerify = _existingCredentials.Current.OwnerRecoveryKey;
		}
		else
		{
			return FieldError(isReconfigure, OwnerRecoveryKeyField, Strings.Setup.GitHub.Errors.RecoveryKeyRequired());
		}

		var candidateConfig = new GitHubBackupConfigSnapshot(
			EntryId: _existingCredentials.Current?.EntryId ?? Guid.Empty,
			Owner: owner,
			Repository: repository,
			Branch: branch,
			PathPrefix: pathPrefix,
			OriginHostId: originHostId,
			PersonalAccessToken: tokenToVerify,
			OwnerRecoveryKey: recoveryKeyToVerify);

		var validation = await _provider
			.ValidateConnectionAsync(candidateConfig, context.Http.UserAgent, cancellationToken)
			.ConfigureAwait(false);

		if (!validation.IsReachable || !validation.IsPrivate)
		{
			return validation.ErrorCode switch
			{
				"repository-public" => FieldError(isReconfigure, RepositoryField, Strings.Setup.GitHub.Errors.RepositoryMustBePrivate()),
				"repository-not-found" => FieldError(isReconfigure, RepositoryField, Strings.Setup.GitHub.Errors.RepositoryNotFound()),
				"unauthorized" or "forbidden" => FieldError(isReconfigure, PersonalAccessTokenField, Strings.Setup.GitHub.Errors.TokenRejected()),
				"rate-limited" => ConfigFlowResult.Error(BuildStep(isReconfigure), Strings.Setup.GitHub.Errors.RateLimited()),
				_ => ConfigFlowResult.Error(BuildStep(isReconfigure), Strings.Setup.GitHub.Errors.ConnectionFailed()),
			};
		}

		var persisted = new Dictionary<string, ConfigFlowValue>
		{
			[DeckSyncVaultConfigFlow.TargetTypeField] = ConfigFlowValue.Plain(GitHubBackupStoreProvider.GitHubProviderId),
			[RepositoryField] = ConfigFlowValue.Plain($"{owner}/{repository}"),
			[BranchField] = ConfigFlowValue.Plain(branch),
			[PathPrefixField] = ConfigFlowValue.Plain(pathPrefix),
			[OriginHostIdField] = ConfigFlowValue.Plain(originHostId),
		};

		if (!string.IsNullOrWhiteSpace(newToken))
		{
			persisted[PersonalAccessTokenField] = ConfigFlowValue.Secret(newToken);
		}

		if (!string.IsNullOrWhiteSpace(newRecoveryKey))
		{
			persisted[OwnerRecoveryKeyField] = ConfigFlowValue.Secret(newRecoveryKey);
		}

		return ConfigFlowResult.Complete($"GitHub ({owner}/{repository})", persisted);
	}

	private static bool IsReconfigure(IConfigFlowContext context) =>
		(context as IConfigFlowEntryContext)?.EntryTitle is not null;

	private static string? ReadString(IReadOnlyDictionary<string, object?> input, string key) =>
		input.TryGetValue(key, out var value) ? value?.ToString() : null;

	private ConfigFlowResult FieldError(bool isReconfigure, string fieldName, LocalizedText message) =>
		ConfigFlowResult.Error(
			BuildStep(isReconfigure),
			message,
			new Dictionary<string, LocalizedText> { [fieldName] = message });

	private ConfigFlowStep BuildStep(bool isReconfigure)
	{
		var current = _existingCredentials.Current;
		return new ConfigFlowStep
		{
			StepId = StepId,
			Title = Strings.Setup.GitHub.Title(),
			Description = Strings.Setup.GitHub.Description(),
			Instructions =
			[
				new ConfigFlowInstruction { Text = Strings.Setup.GitHub.InstructionPrivateRepo() },
				new ConfigFlowInstruction { Text = Strings.Setup.GitHub.InstructionSecrets() },
			],
			Fields =
			[
				ActionParameter.Text(
					RepositoryField,
					label: Strings.Setup.GitHub.Repository.Label(),
					description: Strings.Setup.GitHub.Repository.Description(),
					placeholder: Strings.Setup.GitHub.Repository.Placeholder(),
					defaultValue: current?.FullRepositoryName,
					required: true),
				ActionParameter.Text(
					BranchField,
					label: Strings.Setup.GitHub.Branch.Label(),
					description: Strings.Setup.GitHub.Branch.Description(),
					placeholder: GitHubBackupCredentials.DefaultBranch,
					defaultValue: current?.Branch ?? GitHubBackupCredentials.DefaultBranch,
					required: false),
				ActionParameter.Secret(
					PersonalAccessTokenField,
					label: Strings.Setup.GitHub.Token.Label(),
					description: isReconfigure
						? Strings.Setup.GitHub.Token.ReconfigureDescription()
						: Strings.Setup.GitHub.Token.Description(),
					required: !isReconfigure),
				ActionParameter.Secret(
					OwnerRecoveryKeyField,
					label: Strings.Setup.GitHub.RecoveryKey.Label(),
					description: isReconfigure
						? Strings.Setup.GitHub.RecoveryKey.ReconfigureDescription()
						: Strings.Setup.GitHub.RecoveryKey.Description(),
					required: !isReconfigure),
			],
			AdvancedFields =
			[
				ActionParameter.Text(
					PathPrefixField,
					label: Strings.Setup.GitHub.PathPrefix.Label(),
					description: Strings.Setup.GitHub.PathPrefix.Description(),
					defaultValue: current?.PathPrefix ?? GitHubBackupCredentials.DefaultPathPrefix,
					required: false),
				ActionParameter.Text(
					OriginHostIdField,
					label: Strings.Setup.GitHub.OriginHostId.Label(),
					description: Strings.Setup.GitHub.OriginHostId.Description(),
					defaultValue: current?.OriginHostId ?? GitHubBackupCredentials.ResolveOriginHostId(null),
					required: false),
			],
		};
	}
}
