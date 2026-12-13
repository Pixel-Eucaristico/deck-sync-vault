using System.Globalization;
using System.Text.Json;
using DeckSyncVault.Plugin.HostStorage;
using MacroDeck.Localization;
using MacroDeck.Plugin.Hosting.Transport;
using MacroDeck.Sdk;
using MacroDeck.Sdk.Actions;
using MacroDeck.Sdk.Notifications;
using MacroDeck.Sdk.Widgets;
using Serilog;

namespace DeckSyncVault.Plugin.Integration;

internal interface IHostSessionBridge
{
	IIntegrationContext? CurrentContext { get; }

	void ReportRestartRequired(string applyId, string snapshotId);

	void ClearRestartRequired();

	void ReportRollbackFailure(string applyId, string snapshotId);

	void ReportAuditLogFailure();

	void ClearAuditLogFailure();

	void ReportPendingConflicts(int openConflictCount);
}

/// <summary>
/// Validates host format (INV-5), captures a pre-change snapshot (INV-1), atomically writes a test
/// <c>ActionButton</c> into a profile folder (INV-3, INV-4), probes live reload via <see cref="MacroDeck.Sdk.Decks.IDeckNavigator"/>,
/// and surfaces owner restart confirmation without killing or auto-restarting the host (AD-3).
/// </summary>
public sealed class ApplyTestButtonAction : IActionDefinition
{
	private const string LabelParameter = "label";
	private const string ProfileIdParameter = "profileId";
	private const string FolderIdParameter = "folderId";
	private const string PositionXParameter = "positionX";
	private const string PositionYParameter = "positionY";
	private const string BackgroundColorParameter = "backgroundColor";

	private readonly HostStateAdapter _hostStateAdapter;
	private readonly IHostSessionBridge _sessionBridge;
	private readonly ILogger _logger;

	internal ApplyTestButtonAction(
		HostStateAdapter hostStateAdapter,
		IHostSessionBridge sessionBridge,
		ILogger logger)
	{
		_hostStateAdapter = hostStateAdapter;
		_sessionBridge = sessionBridge;
		_logger = logger.ForContext<ApplyTestButtonAction>();
	}

	public string Id => "apply-test-button";

	public LocalizedText Name => Strings.Actions.ApplyTestButton.Name();

	public LocalizedText Description => Strings.Actions.ApplyTestButton.Description();

	public ActionRiskCategory RiskCategory => ActionRiskCategory.Files;

	public IReadOnlyList<ActionParameter> Parameters { get; } =
	[
		ActionParameter.Text(
			LabelParameter,
			label: Strings.Actions.ApplyTestButton.ButtonLabel.Label(),
			description: Strings.Actions.ApplyTestButton.ButtonLabel.Description(),
			placeholder: Strings.Actions.ApplyTestButton.ButtonLabel.Placeholder(),
			defaultValue: ProfileButtonMutator.DefaultButtonLabel,
			required: true),
		ActionParameter.Text(
			ProfileIdParameter,
			label: Strings.Actions.ApplyTestButton.ProfileId.Label(),
			description: Strings.Actions.ApplyTestButton.ProfileId.Description(),
			required: false),
		ActionParameter.Text(
			FolderIdParameter,
			label: Strings.Actions.ApplyTestButton.FolderId.Label(),
			description: Strings.Actions.ApplyTestButton.FolderId.Description(),
			required: false),
		ActionParameter.Number(
			PositionXParameter,
			label: Strings.Actions.ApplyTestButton.PositionX.Label(),
			min: 0,
			step: 1,
			required: false),
		ActionParameter.Number(
			PositionYParameter,
			label: Strings.Actions.ApplyTestButton.PositionY.Label(),
			min: 0,
			step: 1,
			required: false),
		ActionParameter.Color(
			BackgroundColorParameter,
			label: Strings.Actions.ApplyTestButton.BackgroundColor.Label(),
			defaultValue: ProfileButtonMutator.DefaultBackgroundColor),
	];

	public MacroDeckPlatform Platforms => MacroDeckPlatform.All;

	public IActionExecutor CreateExecutor() =>
		new Executor(_hostStateAdapter, _sessionBridge, _logger);

	private sealed record PreparedButtonUpdate(
		ProfileMutationResult Mutation,
		WidgetTargetInfo? PreApplyWidget);

	private sealed class Executor : IActionExecutor
	{
		private readonly HostStateAdapter _hostStateAdapter;
		private readonly IHostSessionBridge _sessionBridge;
		private readonly ILogger _logger;

		public Executor(
			HostStateAdapter hostStateAdapter,
			IHostSessionBridge sessionBridge,
			ILogger logger)
		{
			_hostStateAdapter = hostStateAdapter;
			_sessionBridge = sessionBridge;
			_logger = logger;
		}

		public async Task<ActionResult> ExecuteAsync(ActionExecutionContext context)
		{
			if (!TryParseOptionalInt(context.Parameters.GetValueOrDefault(PositionXParameter), out var positionX)
				|| !TryParseOptionalInt(context.Parameters.GetValueOrDefault(PositionYParameter), out var positionY))
			{
				return ActionResult.Failed(
					ActionErrorCodes.InvalidParameter,
					Strings.Errors.InvalidButtonParameters());
			}

			var label = ReadOptionalString(context.Parameters, LabelParameter);
			if (string.IsNullOrWhiteSpace(label))
			{
				return ActionResult.Failed(
					ActionErrorCodes.InvalidParameter,
					Strings.Errors.InvalidButtonParameters());
			}

			var profileId = ReadOptionalString(context.Parameters, ProfileIdParameter);
			var folderId = ReadOptionalString(context.Parameters, FolderIdParameter);
			var backgroundColor = ReadOptionalString(context.Parameters, BackgroundColorParameter);

			try
			{
				var (prepared, applyResult) = await _hostStateAdapter
					.ApplyPreparedUpdateSerializedAsync(
						async (inspection, ct) =>
						{
							var mutation = await ProfileButtonMutator
								.PrepareTestButtonUpdateAsync(
									inspection.Paths.DataDirectory,
									new TestButtonUpdateRequest(
										ProfileId: profileId,
										FolderId: folderId,
										Label: label,
										PositionX: positionX,
										PositionY: positionY,
										BackgroundColor: backgroundColor),
									ct)
								.ConfigureAwait(false);

							var preApplyWidget = _sessionBridge.CurrentContext?.Widgets
								.GetWidgets()
								.FirstOrDefault(w => string.Equals(w.Id, mutation.WidgetId, StringComparison.OrdinalIgnoreCase));

							var updateRequest = new StagedDeckUpdateRequest(
								Changes: [mutation.FileChange],
								Reason: $"apply-test-button:{mutation.WidgetId}",
								OriginTag: "local-test-action");

							return (new PreparedButtonUpdate(mutation, preApplyWidget), updateRequest);
						},
						(state, ct) => ProbeHostReloadAsync(state.Mutation, state.PreApplyWidget, ct),
						context.CancellationToken)
					.ConfigureAwait(false);

				var mutation = prepared.Mutation;

				if (!applyResult.AuditPersisted)
				{
					_sessionBridge.ReportAuditLogFailure();
				}
				else
				{
					_sessionBridge.ClearAuditLogFailure();
				}

				if (applyResult.ReloadOutcome == ApplyReloadOutcome.RestartConfirmationRequired)
				{
					_sessionBridge.ReportRestartRequired(applyResult.ApplyId, applyResult.SnapshotId);
					await TryShowRestartConfirmationDialogAsync(context.CancellationToken).ConfigureAwait(false);

					_logger.Information(
						"Test button {WidgetId} committed in profile {ProfileId} folder {FolderId} at ({X},{Y}); awaiting owner restart confirmation (AD-3).",
						mutation.WidgetId,
						mutation.ProfileId,
						mutation.FolderId,
						mutation.PositionX,
						mutation.PositionY);

					if (!applyResult.AuditPersisted)
					{
						return ActionResult.Failed(ActionErrorCodes.ProviderError, Strings.Errors.AuditWriteFailed());
					}

					return ActionResult.Accepted(Strings.Status.RestartRequired());
				}

				_sessionBridge.ClearRestartRequired();

				if (!applyResult.AuditPersisted)
				{
					return ActionResult.Failed(ActionErrorCodes.ProviderError, Strings.Errors.AuditWriteFailed());
				}

				_logger.Information(
					"Test button {WidgetId} committed and live-verified in profile {ProfileId} folder {FolderId} at ({X},{Y}).",
					mutation.WidgetId,
					mutation.ProfileId,
					mutation.FolderId,
					mutation.PositionX,
					mutation.PositionY);

				return ActionResult.Success();
			}
			catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (HostVersionMismatchException ex)
			{
				_logger.Error("Test button apply aborted due to host version mismatch: {Message}", ex.Message);
				return ActionResult.Failed(ActionErrorCodes.Unavailable, Strings.Errors.HostVersionMismatch());
			}
			catch (HostDataNotFoundException ex)
			{
				_logger.Warning("Test button apply aborted because host data or target was missing: {Message}", ex.Message);
				return ActionResult.Failed(ActionErrorCodes.NotFound, Strings.Errors.HostDataMissing());
			}
			catch (UnsafeHostPathException ex)
			{
				_logger.Error("Test button apply rejected an unsafe host path: {Message}", ex.Message);
				return ActionResult.Failed(ActionErrorCodes.InvalidParameter, Strings.Errors.UnsafePathRejected());
			}
			catch (SnapshotLeakDetectedException ex)
			{
				_logger.Error("Test button apply failed exclusion or secret verification: {Message}", ex.Message);
				return ActionResult.Failed(ActionErrorCodes.ProviderError, Strings.Errors.SnapshotVerificationFailed());
			}
			catch (DeckApplyFailedException ex)
			{
				if (ex.RollbackSucceeded)
				{
					_logger.Error(
						"Test button apply {ApplyId} failed and rolled back to snapshot {SnapshotId}.",
						ex.ApplyId,
						ex.SnapshotId);
					return ActionResult.Failed(ActionErrorCodes.ProviderError, Strings.Errors.ApplyRolledBack());
				}

				_logger.Error(
					"Test button apply {ApplyId} failed and rollback from snapshot {SnapshotId} also failed.",
					ex.ApplyId,
					ex.SnapshotId);
				_sessionBridge.ReportRollbackFailure(ex.ApplyId, ex.SnapshotId);
				return ActionResult.Failed(ActionErrorCodes.ProviderError, Strings.Errors.ApplyRollbackFailed());
			}
			catch (ArgumentException ex)
			{
				_logger.Warning("Test button apply rejected invalid parameters: {Message}", ex.Message);
				return ActionResult.Failed(ActionErrorCodes.InvalidParameter, Strings.Errors.InvalidButtonParameters());
			}
			catch (InvalidOperationException ex) when (ex.Message.Contains(
				HostStorageOptions.PluginDataDirectoryEnvironmentVariable,
				StringComparison.Ordinal))
			{
				_logger.Warning("Test button apply could not resolve plugin storage: {Message}", ex.Message);
				return ActionResult.Failed(ActionErrorCodes.NotConfigured, Strings.Errors.PluginStorageUnavailable());
			}
		}

		private Task<ApplyReloadOutcome> ProbeHostReloadAsync(
			ProfileMutationResult mutation,
			WidgetTargetInfo? preApplyWidget,
			CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested();

			var integrationContext = _sessionBridge.CurrentContext;
			if (integrationContext is null)
			{
				return Task.FromResult(ApplyReloadOutcome.RestartConfirmationRequired);
			}

			var profiles = integrationContext.Deck.GetProfiles();
			var folders = integrationContext.Deck.GetFolders();
			var clients = integrationContext.Deck.GetClients();

			var hasProfile = profiles.Any(p => string.Equals(p.Id, mutation.ProfileId, StringComparison.OrdinalIgnoreCase));
			var hasFolder = folders.Any(f => string.Equals(f.Id, mutation.FolderId, StringComparison.OrdinalIgnoreCase));

			var widgets = integrationContext.Widgets.GetWidgets();
			var liveWidget = widgets.FirstOrDefault(w =>
				string.Equals(w.Id, mutation.WidgetId, StringComparison.OrdinalIgnoreCase));

			// When updating an already-loaded widget whose label did not change (e.g. moving positionX/Y or
			// changing backgroundColor), IWidgetApi cannot prove the non-label fields live-reloaded from disk.
			var labelUnchangedOnExistingWidget = !mutation.CreatedNew
				&& preApplyWidget is not null
				&& string.Equals(preApplyWidget.Label, mutation.Label, StringComparison.Ordinal);

			var isLiveReloaded = !labelUnchangedOnExistingWidget
				&& hasProfile
				&& hasFolder
				&& liveWidget is not null
				&& string.Equals(liveWidget.Label, mutation.Label, StringComparison.Ordinal);

			_logger.Information(
				"Probed Macro Deck host after disk apply via IDeckNavigator ({ProfileCount} profiles, {FolderCount} folders, {ClientCount} clients; liveWidgetVisible={LiveWidgetVisible}).",
				profiles.Count,
				folders.Count,
				clients.Count,
				isLiveReloaded);

			return Task.FromResult(
				isLiveReloaded
					? ApplyReloadOutcome.LiveReloaded
					: ApplyReloadOutcome.RestartConfirmationRequired);
		}

		private async Task TryShowRestartConfirmationDialogAsync(CancellationToken cancellationToken)
		{
			var notificationService = _sessionBridge.CurrentContext?.NotificationService;
			if (notificationService is null)
			{
				return;
			}

			try
			{
				await notificationService
					.ShowAsync(
						new NotificationOptions
						{
							Title = Strings.Notifications.RestartRequired.Title(),
							Message = Strings.Notifications.RestartRequired.Message(),
							Severity = NotificationSeverity.Warning,
							Popup = NotificationPopup.Dialog,
							Inbox = true,
							Dismissible = true,
							Target = NotificationTarget.AdminUi,
							Actions =
							[
								new NotificationAction
								{
									Id = "acknowledge",
									Label = Strings.Notifications.RestartRequired.Acknowledge(),
									Style = NotificationActionStyle.Primary,
								},
							],
						},
						cancellationToken)
					.ConfigureAwait(false);
			}
			catch (NotificationException ex)
			{
				_logger.Warning(
					"Restart confirmation dialog could not be displayed ({ErrorCode}); falling back to integration issue and action status (AD-3).",
					ex.ErrorCode);
			}
			catch (HostInvocationException ex)
			{
				_logger.Warning(
					"Restart confirmation dialog failed over host transport ({ErrorCode}); falling back to integration issue and action status (AD-3).",
					ex.Code);
			}
		}

		private static string? ReadOptionalString(IReadOnlyDictionary<string, object> parameters, string key)
		{
			if (!parameters.TryGetValue(key, out var rawValue) || rawValue is null)
			{
				return null;
			}

			var text = rawValue switch
			{
				string s => s,
				JsonElement element when element.ValueKind == JsonValueKind.String => element.GetString(),
				JsonElement element when element.ValueKind == JsonValueKind.Null => null,
				_ => rawValue.ToString(),
			};

			return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
		}

		private static bool TryParseOptionalInt(object? rawValue, out int? result)
		{
			if (rawValue is null)
			{
				result = null;
				return true;
			}

			switch (rawValue)
			{
				case int intValue:
					result = intValue;
					return intValue >= 0;
				case long longValue when longValue is >= 0 and <= int.MaxValue:
					result = (int)longValue;
					return true;
				case double doubleValue when double.IsFinite(doubleValue)
					&& Math.Abs(doubleValue - Math.Truncate(doubleValue)) < double.Epsilon
					&& doubleValue is >= 0 and <= int.MaxValue:
					result = (int)doubleValue;
					return true;
				case decimal decimalValue when decimalValue == Math.Truncate(decimalValue)
					&& decimalValue is >= 0 and <= int.MaxValue:
					result = (int)decimalValue;
					return true;
				case string text:
					if (string.IsNullOrWhiteSpace(text))
					{
						result = null;
						return true;
					}

					if (int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
						&& parsed >= 0)
					{
						result = parsed;
						return true;
					}

					result = null;
					return false;
				case JsonElement element:
					if (element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
					{
						result = null;
						return true;
					}

					if (element.ValueKind == JsonValueKind.Number
						&& element.TryGetInt32(out var jsonInt)
						&& jsonInt >= 0)
					{
						result = jsonInt;
						return true;
					}

					if (element.ValueKind == JsonValueKind.String)
					{
						return TryParseOptionalInt(element.GetString(), out result);
					}

					result = null;
					return false;
				default:
					result = null;
					return false;
			}
		}
	}
}
