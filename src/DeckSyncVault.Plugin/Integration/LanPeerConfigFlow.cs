using DeckSyncVault.Plugin.Backups;
using DeckSyncVault.Plugin.LanSync;
using MacroDeck.Localization;
using MacroDeck.Sdk.Actions;
using MacroDeck.Sdk.ConfigFlow;

namespace DeckSyncVault.Plugin.Integration;

/// <summary>
/// Host-managed <see cref="IConfigFlow"/> for pairing a counterpart LAN peer using
/// mutual-TLS SHA-256 certificate fingerprint pinning (E04-REQ-05, AD-2, AD-6, INV-6).
/// </summary>
public sealed class LanPeerConfigFlow : IConfigFlow
{
	public const string StepId = "lan-peer";
	public const string TargetTypeValue = "lan-peer";
	public const string DiscoveredPeerField = "discoveredPeer";
	public const string NoPeerSelection = "none";
	public const string ManualPeerSelection = "manual";
	public const string PeerDecisionField = "peerDecision";
	public const string DecisionPair = "pair";
	public const string DecisionBlock = "block";
	public const string DiscoveryModeField = "discoveryMode";
	public const string DiscoveryEnabledValue = "enabled";
	public const string DiscoveryDisabledValue = "disabled";
	public const string PeerIdField = "peerId";
	public const string PeerEndpointField = "peerEndpoint";
	public const string PinnedFingerprintField = "pinnedFingerprint";
	public const string OriginHostIdField = "originHostId";

	private static readonly TimeSpan WizardDiscoveryWait = TimeSpan.FromMilliseconds(600);

	private readonly PeerIdentityStore _identityStore;
	private readonly LanPeerCredentials _existingCredentials;
	private readonly LanPeerDiscoveryService? _discoveryService;
	private readonly LanSecurityPolicyStore? _securityPolicy;

	public LanPeerConfigFlow(
		PeerIdentityStore identityStore,
		LanPeerCredentials existingCredentials,
		LanPeerDiscoveryService? discoveryService = null,
		LanSecurityPolicyStore? securityPolicy = null)
	{
		_identityStore = identityStore ?? throw new ArgumentNullException(nameof(identityStore));
		_existingCredentials = existingCredentials ?? throw new ArgumentNullException(nameof(existingCredentials));
		_discoveryService = discoveryService;
		_securityPolicy = securityPolicy;
	}

	public async Task<ConfigFlowResult> StartAsync(IConfigFlowContext context, CancellationToken cancellationToken)
	{
		if (_discoveryService is not null && (_securityPolicy?.DiscoveryEnabled ?? true))
		{
			await _discoveryService.DiscoverPeersAsync(WizardDiscoveryWait, cancellationToken).ConfigureAwait(false);
		}

		return ConfigFlowResult.Step(BuildStep(context));
	}

	public async Task<ConfigFlowResult> SubmitAsync(
		string stepId,
		IReadOnlyDictionary<string, object?> input,
		IConfigFlowContext context,
		CancellationToken cancellationToken)
	{
		if (!string.Equals(stepId, StepId, StringComparison.Ordinal))
		{
			return ConfigFlowResult.Error(BuildStep(context), Strings.Setup.GitHub.Errors.UnknownStep());
		}

		var rawLocalName = ReadString(input, OriginHostIdField)?.Trim();
		if (!string.IsNullOrWhiteSpace(rawLocalName))
		{
			if (rawLocalName.Length > 64 || rawLocalName.Any(char.IsControl))
			{
				return FieldError(context, OriginHostIdField, Strings.Setup.LanPeer.Errors.InvalidPeerId());
			}

			if (!string.Equals(rawLocalName, _identityStore.PeerId, StringComparison.Ordinal))
			{
				_identityStore.SetPeerId(rawLocalName);
				if (_discoveryService is not null)
				{
					await _discoveryService.AnnounceNowAsync(cancellationToken).ConfigureAwait(false);
				}
			}
		}

		var discoveryMode = ReadString(input, DiscoveryModeField)?.Trim();
		if (!string.IsNullOrWhiteSpace(discoveryMode) && _securityPolicy is not null)
		{
			var wantDiscovery = !string.Equals(discoveryMode, DiscoveryDisabledValue, StringComparison.OrdinalIgnoreCase);
			if (wantDiscovery != _securityPolicy.DiscoveryEnabled)
			{
				if (_discoveryService is not null)
				{
					await _discoveryService.SetDiscoveryEnabledAsync(wantDiscovery, cancellationToken: cancellationToken).ConfigureAwait(false);
				}
				else
				{
					_securityPolicy.SetDiscoveryEnabled(wantDiscovery);
				}
			}
		}

		var selectedDiscovery = ReadString(input, DiscoveredPeerField)?.Trim();
		var isNoSelection = string.Equals(selectedDiscovery, NoPeerSelection, StringComparison.OrdinalIgnoreCase);
		DiscoveredLanPeer? matchedDiscovered = null;
		if (!string.IsNullOrWhiteSpace(selectedDiscovery)
			&& !isNoSelection
			&& !string.Equals(selectedDiscovery, ManualPeerSelection, StringComparison.OrdinalIgnoreCase)
			&& _discoveryService is not null)
		{
			matchedDiscovered = _discoveryService.GetDiscoveredPeers().FirstOrDefault(p =>
				string.Equals(p.FingerprintSha256, selectedDiscovery, StringComparison.OrdinalIgnoreCase));
		}

		var peerDecision = ReadString(input, PeerDecisionField)?.Trim();
		var peerId = ReadString(input, PeerIdField)?.Trim();
		var rawFingerprint = ReadString(input, PinnedFingerprintField);

		if (string.Equals(peerDecision, DecisionBlock, StringComparison.OrdinalIgnoreCase))
		{
			var blockFingerprint = string.IsNullOrWhiteSpace(rawFingerprint)
				? matchedDiscovered?.FingerprintSha256
				: rawFingerprint;

			if (!LanPeerCredentials.TryNormalizeFingerprint(blockFingerprint, out var normalizedBlockFp))
			{
				return FieldError(context, DiscoveredPeerField, Strings.Setup.LanPeer.Errors.SelectPeerToBlock());
			}

			var blockLabel = !string.IsNullOrWhiteSpace(peerId)
				? peerId
				: matchedDiscovered?.PeerId;

			_securityPolicy?.BlockPeer(normalizedBlockFp, blockLabel);
			_discoveryService?.RemoveDiscoveredPeer(normalizedBlockFp);

			return ConfigFlowResult.Error(BuildStep(context), Strings.Setup.LanPeer.PeerBlockedNotice());
		}

		if (isNoSelection && string.IsNullOrWhiteSpace(peerId) && string.IsNullOrWhiteSpace(rawFingerprint))
		{
			return FieldError(context, DiscoveredPeerField, Strings.Setup.LanPeer.Errors.SelectPeerRequired());
		}

		if (string.IsNullOrWhiteSpace(peerId) && matchedDiscovered is not null)
		{
			peerId = matchedDiscovered.PeerId;
		}

		if (string.IsNullOrWhiteSpace(peerId) || peerId.Length > 64)
		{
			return FieldError(context, PeerIdField, Strings.Setup.LanPeer.Errors.InvalidPeerId());
		}

		var rawEndpoint = ReadString(input, PeerEndpointField);
		if (!LanPeerCredentials.TryParseEndpoint(rawEndpoint, out var host, out var port))
		{
			return FieldError(context, PeerEndpointField, Strings.Setup.LanPeer.Errors.InvalidEndpoint());
		}

		if (string.IsNullOrWhiteSpace(rawFingerprint) && matchedDiscovered is not null)
		{
			rawFingerprint = matchedDiscovered.FingerprintSha256;
		}

		if (!LanPeerCredentials.TryNormalizeFingerprint(rawFingerprint, out var normalizedFingerprint))
		{
			return FieldError(context, PinnedFingerprintField, Strings.Setup.LanPeer.Errors.InvalidFingerprint());
		}

		if (_securityPolicy?.IsBlocked(normalizedFingerprint) == true)
		{
			return FieldError(context, PinnedFingerprintField, Strings.Setup.LanPeer.Errors.PeerIsBlocked());
		}

		var originHostId = _identityStore.PeerId;
		var endpointValue = string.Equals(host, LanPeerCredentials.AutoEndpointHost, StringComparison.OrdinalIgnoreCase)
			? LanPeerCredentials.AutoEndpointHost
			: $"{host}:{port}";

		var persisted = new Dictionary<string, ConfigFlowValue>
		{
			[DeckSyncVaultConfigFlow.TargetTypeField] = ConfigFlowValue.Plain(TargetTypeValue),
			[PeerIdField] = ConfigFlowValue.Plain(peerId),
			[PeerEndpointField] = ConfigFlowValue.Plain(endpointValue),
			[PinnedFingerprintField] = ConfigFlowValue.Plain(normalizedFingerprint),
			[OriginHostIdField] = ConfigFlowValue.Plain(originHostId),
		};

		return ConfigFlowResult.Complete($"LAN Peer ({peerId})", persisted);
	}

	private static string? ReadString(IReadOnlyDictionary<string, object?> input, string key) =>
		input.TryGetValue(key, out var value) ? value?.ToString() : null;

	private ConfigFlowResult FieldError(IConfigFlowContext context, string fieldName, LocalizedText message) =>
		ConfigFlowResult.Error(
			BuildStep(context),
			message,
			new Dictionary<string, LocalizedText> { [fieldName] = message });

	private ConfigFlowStep BuildStep(IConfigFlowContext context)
	{
		var current = ResolveEditingPeer(context);
		var instructions = new List<ConfigFlowInstruction>
		{
			new()
			{
				Text = Strings.Setup.LanPeer.InstructionShareFingerprint(),
				Values =
				[
					new ConfigFlowCopyValue
					{
						Label = Strings.Setup.LanPeer.LocalPeerIdLabel(),
						Value = _identityStore.PeerId,
					},
					new ConfigFlowCopyValue
					{
						Label = Strings.Setup.LanPeer.LocalFingerprintLabel(),
						Value = _identityStore.CertificateSha256Fingerprint,
					},
				],
			},
		};

		var discoveredPeers = _discoveryService?.GetDiscoveredPeers() ?? [];
		var discoveredOptions = new List<ActionParameterOption>(discoveredPeers.Count + 2)
		{
			new()
			{
				Value = NoPeerSelection,
				Label = Strings.Setup.LanPeer.DiscoveredPeer.NoneOption(),
			},
		};
		foreach (var discovered in discoveredPeers)
		{
			discoveredOptions.Add(new ActionParameterOption
			{
				Value = discovered.FingerprintSha256,
				Label = $"{discovered.PeerId} ({discovered.EndpointDisplay} - {discovered.Platform})",
			});
		}

		discoveredOptions.Add(new ActionParameterOption
		{
			Value = ManualPeerSelection,
			Label = Strings.Setup.LanPeer.DiscoveredPeer.ManualOption(),
		});

		string defaultSelection;
		if (current is not null)
		{
			defaultSelection = discoveredPeers.Any(p =>
				string.Equals(p.FingerprintSha256, current.PinnedCertificateSha256, StringComparison.OrdinalIgnoreCase))
				? current.PinnedCertificateSha256
				: ManualPeerSelection;
		}
		else
		{
			// Never pre-select a discovered machine automatically: require explicit user choice.
			defaultSelection = NoPeerSelection;
		}

		var discoveryEnabled = _securityPolicy?.DiscoveryEnabled ?? true;

		if (discoveredPeers.Count > 0)
		{
			var copyValues = new List<ConfigFlowCopyValue>(discoveredPeers.Count * 2);
			foreach (var discovered in discoveredPeers)
			{
				copyValues.Add(new ConfigFlowCopyValue
				{
					Label = $"{discovered.PeerId} ({discovered.Platform} - {discovered.EndpointDisplay})",
					Value = discovered.PeerId,
				});
				copyValues.Add(new ConfigFlowCopyValue
				{
					Label = $"{discovered.PeerId} SHA-256",
					Value = discovered.FingerprintSha256,
				});
			}

			instructions.Add(new ConfigFlowInstruction
			{
				Text = Strings.Setup.LanPeer.InstructionDiscoveredPeers(),
				Values = copyValues,
			});
		}

		return new ConfigFlowStep
		{
			StepId = StepId,
			Title = Strings.Setup.LanPeer.Title(),
			Description = Strings.Setup.LanPeer.Description(),
			Instructions = instructions,
			Fields =
			[
				ActionParameter.Text(
					OriginHostIdField,
					label: Strings.Setup.LanPeer.LocalName.Label(),
					description: Strings.Setup.LanPeer.LocalName.Description(),
					placeholder: Strings.Setup.LanPeer.LocalName.Placeholder(),
					defaultValue: _identityStore.PeerId,
					required: false),
				ActionParameter.Choice(
					DiscoveryModeField,
					[
						new ActionParameterOption { Value = DiscoveryEnabledValue, Label = Strings.Setup.LanPeer.DiscoveryMode.EnabledOption() },
						new ActionParameterOption { Value = DiscoveryDisabledValue, Label = Strings.Setup.LanPeer.DiscoveryMode.DisabledOption() },
					],
					label: Strings.Setup.LanPeer.DiscoveryMode.Label(),
					description: Strings.Setup.LanPeer.DiscoveryMode.Description(),
					defaultValue: discoveryEnabled ? DiscoveryEnabledValue : DiscoveryDisabledValue,
					required: true),
				ActionParameter.Choice(
					DiscoveredPeerField,
					discoveredOptions,
					label: Strings.Setup.LanPeer.DiscoveredPeer.Label(),
					description: discoveredPeers.Count > 0
						? Strings.Setup.LanPeer.DiscoveredPeer.DescriptionFound()
						: Strings.Setup.LanPeer.DiscoveredPeer.DescriptionEmpty(),
					defaultValue: defaultSelection,
					required: true),
				ActionParameter.Choice(
					PeerDecisionField,
					[
						new ActionParameterOption { Value = DecisionPair, Label = Strings.Setup.LanPeer.Decision.PairOption() },
						new ActionParameterOption { Value = DecisionBlock, Label = Strings.Setup.LanPeer.Decision.BlockOption() },
					],
					label: Strings.Setup.LanPeer.Decision.Label(),
					description: Strings.Setup.LanPeer.Decision.Description(),
					defaultValue: DecisionPair,
					required: true),
				ActionParameter.Text(
					PeerIdField,
					label: Strings.Setup.LanPeer.PeerId.Label(),
					description: Strings.Setup.LanPeer.PeerId.Description(),
					placeholder: Strings.Setup.LanPeer.PeerId.Placeholder(),
					defaultValue: current?.PeerId,
					required: false),
				ActionParameter.Text(
					PeerEndpointField,
					label: Strings.Setup.LanPeer.Endpoint.Label(),
					description: Strings.Setup.LanPeer.Endpoint.Description(),
					placeholder: LanPeerCredentials.AutoEndpointHost,
					defaultValue: current?.EndpointDisplay ?? LanPeerCredentials.AutoEndpointHost,
					required: false),
				ActionParameter.Text(
					PinnedFingerprintField,
					label: Strings.Setup.LanPeer.Fingerprint.Label(),
					description: Strings.Setup.LanPeer.Fingerprint.Description(),
					placeholder: Strings.Setup.LanPeer.Fingerprint.Placeholder(),
					defaultValue: current?.PinnedCertificateSha256,
					required: false),
			],
		};
	}

	private LanPeerConfigSnapshot? ResolveEditingPeer(IConfigFlowContext context)
	{
		if (context is not IConfigFlowEntryContext entryContext)
		{
			return null;
		}

		if (!string.IsNullOrWhiteSpace(entryContext.EntryTitle)
			&& entryContext.EntryTitle.StartsWith("LAN Peer (", StringComparison.OrdinalIgnoreCase)
			&& entryContext.EntryTitle.EndsWith(')'))
		{
			var extractedPeerId = entryContext.EntryTitle["LAN Peer (".Length..^1];
			return _existingCredentials.FindByPeerId(extractedPeerId);
		}

		return null;
	}
}
