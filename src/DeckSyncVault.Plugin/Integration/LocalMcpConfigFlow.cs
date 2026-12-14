using DeckSyncVault.Plugin.HostStorage;
using MacroDeck.Localization;
using MacroDeck.Sdk.Actions;
using MacroDeck.Sdk.ConfigFlow;

namespace DeckSyncVault.Plugin.Integration;

/// <summary>
/// Host-managed <see cref="IConfigFlow"/> for configuring Macro Deck 3's local loopback MCP endpoint
/// so synced profiles, folders, widgets, scripts, and automations apply live without restarting Macro Deck.
/// </summary>
public sealed class LocalMcpConfigFlow : IConfigFlow
{
	public const string StepId = "local-mcp";
	public const string TargetTypeValue = "local-mcp";
	public const string EndpointUrlField = "mcpEndpointUrl";
	public const string AccessTokenField = "mcpAccessToken";

	private readonly LiveMcpDeckApplier _applier;
	private readonly LocalMcpCredentials _existingCredentials;

	public LocalMcpConfigFlow(LiveMcpDeckApplier applier, LocalMcpCredentials existingCredentials)
	{
		_applier = applier ?? throw new ArgumentNullException(nameof(applier));
		_existingCredentials = existingCredentials ?? throw new ArgumentNullException(nameof(existingCredentials));
	}

	public Task<ConfigFlowResult> StartAsync(IConfigFlowContext context, CancellationToken cancellationToken) =>
		Task.FromResult(ConfigFlowResult.Step(BuildStep()));

	public async Task<ConfigFlowResult> SubmitAsync(
		string stepId,
		IReadOnlyDictionary<string, object?> input,
		IConfigFlowContext context,
		CancellationToken cancellationToken)
	{
		if (!string.Equals(stepId, StepId, StringComparison.Ordinal))
		{
			return ConfigFlowResult.Error(BuildStep(), Strings.Setup.GitHub.Errors.UnknownStep());
		}

		var rawEndpoint = ReadString(input, EndpointUrlField);
		if (!LocalMcpCredentials.TryParseLoopbackEndpoint(rawEndpoint, out var endpointUri))
		{
			return FieldError(EndpointUrlField, Strings.Setup.LocalMcp.Errors.InvalidEndpoint());
		}

		var rawToken = ReadString(input, AccessTokenField)?.Trim();
		if (string.IsNullOrWhiteSpace(rawToken))
		{
			rawToken = _existingCredentials.Current?.AccessToken;
		}

		if (!LocalMcpCredentials.IsValidTokenFormat(rawToken))
		{
			return FieldError(AccessTokenField, Strings.Setup.LocalMcp.Errors.InvalidToken());
		}

		var (ok, _) = await _applier.TestConnectionAsync(endpointUri, rawToken!, cancellationToken).ConfigureAwait(false);
		if (!ok)
		{
			return ConfigFlowResult.Error(BuildStep(), Strings.Setup.LocalMcp.Errors.ConnectionFailed());
		}

		var persisted = new Dictionary<string, ConfigFlowValue>
		{
			[DeckSyncVaultConfigFlow.TargetTypeField] = ConfigFlowValue.Plain(TargetTypeValue),
			[EndpointUrlField] = ConfigFlowValue.Plain(endpointUri.ToString()),
			[AccessTokenField] = ConfigFlowValue.Secret(rawToken!),
		};

		return ConfigFlowResult.Complete($"Live Sync API ({endpointUri.Authority})", persisted);
	}

	private static string? ReadString(IReadOnlyDictionary<string, object?> input, string key) =>
		input.TryGetValue(key, out var value) ? value?.ToString() : null;

	private ConfigFlowResult FieldError(string fieldName, LocalizedText message) =>
		ConfigFlowResult.Error(
			BuildStep(),
			message,
			new Dictionary<string, LocalizedText> { [fieldName] = message });

	private ConfigFlowStep BuildStep()
	{
		var current = _existingCredentials.Current;
		return new ConfigFlowStep
		{
			StepId = StepId,
			Title = Strings.Setup.LocalMcp.Title(),
			Description = Strings.Setup.LocalMcp.Description(),
			Instructions =
			[
				new ConfigFlowInstruction
				{
					Text = Strings.Setup.LocalMcp.Instructions(),
				},
			],
			Fields =
			[
				ActionParameter.Text(
					EndpointUrlField,
					label: Strings.Setup.LocalMcp.Endpoint.Label(),
					description: Strings.Setup.LocalMcp.Endpoint.Description(),
					placeholder: LocalMcpCredentials.DefaultEndpointUrl,
					defaultValue: current?.EndpointUri.ToString() ?? LocalMcpCredentials.DefaultEndpointUrl,
					required: false),
				ActionParameter.Secret(
					AccessTokenField,
					label: Strings.Setup.LocalMcp.Token.Label(),
					description: Strings.Setup.LocalMcp.Token.Description(),
					required: current is null),
			],
		};
	}
}
