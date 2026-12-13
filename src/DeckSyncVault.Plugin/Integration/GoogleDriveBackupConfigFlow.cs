using System.Globalization;
using DeckSyncVault.Plugin.Backups;
using DeckSyncVault.Plugin.Snapshots;
using MacroDeck.Localization;
using MacroDeck.Sdk.Actions;
using MacroDeck.Sdk.ConfigFlow;

namespace DeckSyncVault.Plugin.Integration;

/// <summary>
/// Multi-step OAuth 2.0 + S256 PKCE <see cref="IConfigFlow"/> for Google Drive backup (E03-REQ-01, AD-6, INV-4).
/// Ships zero embedded OAuth client secrets; the owner supplies their own client credentials and recovery key.
/// </summary>
public sealed class GoogleDriveBackupConfigFlow : IConfigFlow
{
	public const string SetupStepId = "google-drive-setup";
	public const string AuthorizeStepId = "google-drive-authorize";
	public const string TargetTypeField = "targetType";
	public const string TargetTypeValue = GoogleDriveBackupStoreProvider.GoogleDriveProviderId;
	public const string ClientIdField = "clientId";
	public const string ClientSecretField = "clientSecret";
	public const string AccessTokenField = "accessToken";
	public const string RefreshTokenField = "refreshToken";
	public const string AccessTokenExpiresAtUtcField = "accessTokenExpiresAtUtc";
	public const string FolderNameField = "folderName";
	public const string OriginHostIdField = "originHostId";
	public const string OwnerRecoveryKeyField = "ownerRecoveryKey";

	private readonly GoogleDriveBackupStoreProvider _provider;
	private readonly GoogleDriveBackupCredentials _existingCredentials;

	// Ephemeral per-flow PKCE state kept strictly in memory and cleared immediately after code exchange (INV-4).
	private PendingOAuthSession? _pending;

	public GoogleDriveBackupConfigFlow(
		GoogleDriveBackupStoreProvider provider,
		GoogleDriveBackupCredentials existingCredentials)
	{
		_provider = provider ?? throw new ArgumentNullException(nameof(provider));
		_existingCredentials = existingCredentials ?? throw new ArgumentNullException(nameof(existingCredentials));
	}

	public Task<ConfigFlowResult> StartAsync(IConfigFlowContext context, CancellationToken cancellationToken)
	{
		var isReconfigure = IsReconfigure(context);
		return Task.FromResult(ConfigFlowResult.Step(BuildSetupStep(context, isReconfigure)));
	}

	public async Task<ConfigFlowResult> SubmitAsync(
		string stepId,
		IReadOnlyDictionary<string, object?> input,
		IConfigFlowContext context,
		CancellationToken cancellationToken)
	{
		var isReconfigure = IsReconfigure(context);

		if (string.Equals(stepId, SetupStepId, StringComparison.Ordinal))
		{
			return HandleSetupStep(input, context, isReconfigure);
		}

		if (string.Equals(stepId, AuthorizeStepId, StringComparison.Ordinal))
		{
			return await HandleAuthorizeStepAsync(context, isReconfigure, cancellationToken).ConfigureAwait(false);
		}

		return ConfigFlowResult.Error(BuildSetupStep(context, isReconfigure), Strings.Setup.GitHub.Errors.UnknownStep());
	}

	private ConfigFlowResult HandleSetupStep(
		IReadOnlyDictionary<string, object?> input,
		IConfigFlowContext context,
		bool isReconfigure)
	{
		var rawClientId = ReadString(input, ClientIdField);
		if (!GoogleDriveBackupCredentials.TryValidateClientId(rawClientId, out var clientId))
		{
			return FieldError(context, isReconfigure, ClientIdField, Strings.Setup.GoogleDrive.Errors.InvalidClientId());
		}

		var rawFolderName = ReadString(input, FolderNameField);
		if (!GoogleDriveBackupCredentials.TryNormalizeFolderName(rawFolderName, out var folderName))
		{
			return FieldError(context, isReconfigure, FolderNameField, Strings.Setup.GoogleDrive.Errors.InvalidFolderName());
		}

		var originHostId = GitHubBackupCredentials.ResolveOriginHostId(ReadString(input, OriginHostIdField));

		var submittedClientSecret = ReadString(input, ClientSecretField)?.Trim();
		string? effectiveClientSecret;
		string? newClientSecret = null;
		if (!string.IsNullOrWhiteSpace(submittedClientSecret))
		{
			effectiveClientSecret = submittedClientSecret;
			newClientSecret = submittedClientSecret;
		}
		else if (isReconfigure)
		{
			effectiveClientSecret = _existingCredentials.Current?.ClientSecret;
		}
		else
		{
			effectiveClientSecret = null;
		}

		var submittedRecoveryKey = ReadString(input, OwnerRecoveryKeyField)?.Trim();
		string? newRecoveryKey = null;
		if (!string.IsNullOrWhiteSpace(submittedRecoveryKey))
		{
			if (submittedRecoveryKey.Length < SnapshotEnvelopeCipher.MinRecoveryKeyLength)
			{
				return FieldError(context, isReconfigure, OwnerRecoveryKeyField, Strings.Setup.GitHub.Errors.RecoveryKeyTooShort());
			}

			newRecoveryKey = submittedRecoveryKey;
		}
		else if (!isReconfigure || string.IsNullOrWhiteSpace(_existingCredentials.Current?.OwnerRecoveryKey))
		{
			return FieldError(context, isReconfigure, OwnerRecoveryKeyField, Strings.Setup.GitHub.Errors.RecoveryKeyRequired());
		}

		// Generate RFC 7636 S256 PKCE verifier/challenge and hand off authorization to Macro Deck's OAuth redirect endpoint.
		var codeVerifier = GoogleDriveBackupCredentials.GeneratePkceCodeVerifier();
		var codeChallenge = GoogleDriveBackupCredentials.ComputePkceS256Challenge(codeVerifier);
		var authUrl = _provider.BuildAuthorizationUrl(
			clientId,
			context.OAuth.RedirectUri,
			context.OAuth.State,
			codeChallenge);

		_pending = new PendingOAuthSession(
			ClientId: clientId,
			EffectiveClientSecret: effectiveClientSecret,
			NewClientSecret: newClientSecret,
			NewRecoveryKey: newRecoveryKey,
			FolderName: folderName,
			OriginHostId: originHostId,
			CodeVerifier: codeVerifier);

		return ConfigFlowResult.External(authUrl, resumeStepId: AuthorizeStepId);
	}

	private async Task<ConfigFlowResult> HandleAuthorizeStepAsync(
		IConfigFlowContext context,
		bool isReconfigure,
		CancellationToken cancellationToken)
	{
		var pending = _pending;
		if (pending is null)
		{
			return ConfigFlowResult.Error(BuildSetupStep(context, isReconfigure), Strings.Setup.GoogleDrive.Errors.SessionExpired());
		}

		var authCode = context.OAuth.AuthorizationCode;
		if (string.IsNullOrWhiteSpace(authCode))
		{
			return ConfigFlowResult.Error(BuildSetupStep(context, isReconfigure), Strings.Setup.GoogleDrive.Errors.AuthorizationNotCompleted());
		}

		GoogleOAuthTokenResult tokens;
		try
		{
			tokens = await _provider
				.ExchangeAuthorizationCodeAsync(
					pending.ClientId,
					pending.EffectiveClientSecret,
					authCode,
					pending.CodeVerifier,
					context.OAuth.RedirectUri,
					context.Http.UserAgent,
					cancellationToken)
				.ConfigureAwait(false);
		}
		catch (BackupStoreException)
		{
			_pending = null;
			return ConfigFlowResult.Error(BuildSetupStep(context, isReconfigure), Strings.Setup.GoogleDrive.Errors.TokenExchangeFailed());
		}
		finally
		{
			// Ensure PKCE code_verifier does not linger after the single code exchange attempt.
			_pending = null;
		}

		var effectiveRefreshToken = !string.IsNullOrWhiteSpace(tokens.RefreshToken)
			? tokens.RefreshToken
			: _existingCredentials.Current?.RefreshToken;

		if (string.IsNullOrWhiteSpace(effectiveRefreshToken))
		{
			return ConfigFlowResult.Error(BuildSetupStep(context, isReconfigure), Strings.Setup.GoogleDrive.Errors.RefreshTokenMissing());
		}

		var persisted = new Dictionary<string, ConfigFlowValue>
		{
			[TargetTypeField] = ConfigFlowValue.Plain(TargetTypeValue),
			[ClientIdField] = ConfigFlowValue.Plain(pending.ClientId),
			[FolderNameField] = ConfigFlowValue.Plain(pending.FolderName),
			[OriginHostIdField] = ConfigFlowValue.Plain(pending.OriginHostId),
			[AccessTokenExpiresAtUtcField] = ConfigFlowValue.Plain(tokens.ExpiresAtUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)),
			[AccessTokenField] = ConfigFlowValue.Secret(tokens.AccessToken),
			[RefreshTokenField] = ConfigFlowValue.Secret(effectiveRefreshToken),
		};

		if (!string.IsNullOrWhiteSpace(pending.NewClientSecret))
		{
			persisted[ClientSecretField] = ConfigFlowValue.Secret(pending.NewClientSecret);
		}

		if (!string.IsNullOrWhiteSpace(pending.NewRecoveryKey))
		{
			persisted[OwnerRecoveryKeyField] = ConfigFlowValue.Secret(pending.NewRecoveryKey);
		}

		return ConfigFlowResult.Complete($"Google Drive ({pending.FolderName})", persisted);
	}

	private static bool IsReconfigure(IConfigFlowContext context) =>
		(context as IConfigFlowEntryContext)?.EntryTitle is not null;

	private static string? ReadString(IReadOnlyDictionary<string, object?> input, string key) =>
		input.TryGetValue(key, out var value) ? value?.ToString() : null;

	private ConfigFlowResult FieldError(IConfigFlowContext context, bool isReconfigure, string fieldName, LocalizedText message) =>
		ConfigFlowResult.Error(
			BuildSetupStep(context, isReconfigure),
			message,
			new Dictionary<string, LocalizedText> { [fieldName] = message });

	private ConfigFlowStep BuildSetupStep(IConfigFlowContext context, bool isReconfigure)
	{
		var current = _existingCredentials.Current;
		return new ConfigFlowStep
		{
			StepId = SetupStepId,
			Title = Strings.Setup.GoogleDrive.Title(),
			Description = Strings.Setup.GoogleDrive.Description(),
			Instructions =
			[
				new ConfigFlowInstruction { Text = Strings.Setup.GoogleDrive.InstructionOAuthClient() },
				new ConfigFlowInstruction
				{
					Text = Strings.Setup.GoogleDrive.InstructionRedirectUri(),
					Values =
					[
						new ConfigFlowCopyValue
						{
							Label = Strings.Setup.GoogleDrive.RedirectUriLabel(),
							Value = context.OAuth.RedirectUri,
						},
					],
				},
			],
			Fields =
			[
				ActionParameter.Text(
					ClientIdField,
					label: Strings.Setup.GoogleDrive.ClientId.Label(),
					description: Strings.Setup.GoogleDrive.ClientId.Description(),
					placeholder: Strings.Setup.GoogleDrive.ClientId.Placeholder(),
					defaultValue: current?.ClientId,
					required: true),
				ActionParameter.Secret(
					ClientSecretField,
					label: Strings.Setup.GoogleDrive.ClientSecret.Label(),
					description: Strings.Setup.GoogleDrive.ClientSecret.Description(),
					required: false),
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
					FolderNameField,
					label: Strings.Setup.GoogleDrive.FolderName.Label(),
					description: Strings.Setup.GoogleDrive.FolderName.Description(),
					defaultValue: current?.FolderName ?? GoogleDriveBackupCredentials.DefaultFolderName,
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

	private sealed record PendingOAuthSession(
		string ClientId,
		string? EffectiveClientSecret,
		string? NewClientSecret,
		string? NewRecoveryKey,
		string FolderName,
		string OriginHostId,
		string CodeVerifier);
}
