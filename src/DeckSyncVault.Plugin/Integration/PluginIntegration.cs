using System.Globalization;
using System.Text;
using DeckSyncVault.Plugin.Backups;
using DeckSyncVault.Plugin.HostStorage;
using DeckSyncVault.Plugin.LanSync;
using MacroDeck.Localization;
using MacroDeck.Plugin.Hosting.Transport;
using MacroDeck.Sdk;
using MacroDeck.Sdk.Actions;
using MacroDeck.Sdk.ConfigFlow;
using MacroDeck.Sdk.Issues;
using MacroDeck.Sdk.Notifications;
using MacroDeck.Sdk.Variables;
using Serilog;

namespace DeckSyncVault.Plugin.Integration;

/// <summary>
/// Deck Sync Vault plugin integration entrypoint, coordinating official <c>macrodeck-mcp/1</c> local API
/// snapshots/rollbacks, encrypted GitHub and Google Drive backups, real-time bidirectional LAN mTLS sync,
/// and destructive-only user confirmation dialogs.
/// </summary>
public sealed class PluginIntegration :
	IPluginIntegration,
	IConfigFlowProvider,
	IConfigEntryLifecycle,
	IIntegrationIssueProvider,
	IVariableProvider,
	IHostSessionBridge
{
	public const string LocalApiNotConfiguredIssueId = "local-api-not-configured";
	public const string LocalApiUnavailableIssueId = "local-api-unavailable";
	public const string HostVersionMismatchIssueId = "host-version-mismatch";
	public const string AuditLogFailedIssueId = "audit-log-failed";
	public const string SyncConflictsPendingIssueId = "sync-conflicts-pending";

	public const string DestructiveConfirmActionApply = "apply";
	public const string DestructiveConfirmActionKeep = "keep";

	private static readonly TimeSpan DestructiveConfirmTimeout = TimeSpan.FromSeconds(45);

	private readonly HostStateAdapter _hostStateAdapter;
	private readonly GitHubBackupStoreProvider _gitHubProvider;
	private readonly GitHubBackupCredentials _gitHubCredentials;
	private readonly GoogleDriveBackupStoreProvider _driveProvider;
	private readonly GoogleDriveBackupCredentials _driveCredentials;
	private readonly PeerIdentityStore _peerIdentityStore;
	private readonly LanPeerCredentials _lanPeerCredentials;
	private readonly LanPeerDiscoveryService _discoveryService;
	private readonly LanSecurityPolicyStore _lanSecurityPolicy;
	private readonly LanRealtimeSyncWatcher _realtimeWatcher;
	private readonly LocalMcpCredentials _localMcpCredentials;
	private readonly LiveMcpDeckApplier _liveMcpApplier;
	private readonly LanSyncCoordinator _lanSyncCoordinator;
	private readonly VaultStatusTracker _statusTracker;
	private readonly ILogger _logger;
	private readonly Lock _stateLock = new();
	private readonly Dictionary<string, IntegrationIssue> _activeIssues = new(StringComparer.Ordinal);
	private IIntegrationContext? _context;

	public PluginIntegration(
		HostStateAdapter hostStateAdapter,
		PreChangeSnapshotStore snapshotStore,
		GitHubBackupStoreProvider gitHubProvider,
		GitHubBackupCredentials gitHubCredentials,
		GitHubBackupCoordinator gitHubCoordinator,
		GoogleDriveBackupStoreProvider driveProvider,
		GoogleDriveBackupCredentials driveCredentials,
		GoogleDriveBackupCoordinator driveCoordinator,
		BackupRestoreCoordinator restoreCoordinator,
		PeerIdentityStore peerIdentityStore,
		LanPeerCredentials lanPeerCredentials,
		LanPeerDiscoveryService discoveryService,
		LanSecurityPolicyStore lanSecurityPolicy,
		LanRealtimeSyncWatcher realtimeWatcher,
		LanPeerTlsChannel lanPeerTlsChannel,
		SyncConflictStore syncConflictStore,
		LocalMcpCredentials localMcpCredentials,
		LiveMcpDeckApplier liveMcpApplier,
		LanSyncCoordinator lanSyncCoordinator,
		VaultStatusTracker statusTracker,
		ILogger logger)
	{
		_hostStateAdapter = hostStateAdapter;
		_gitHubProvider = gitHubProvider;
		_gitHubCredentials = gitHubCredentials;
		_driveProvider = driveProvider;
		_driveCredentials = driveCredentials;
		_peerIdentityStore = peerIdentityStore;
		_lanPeerCredentials = lanPeerCredentials;
		_discoveryService = discoveryService;
		_lanSecurityPolicy = lanSecurityPolicy;
		_realtimeWatcher = realtimeWatcher;
		_localMcpCredentials = localMcpCredentials;
		_liveMcpApplier = liveMcpApplier;
		_lanSyncCoordinator = lanSyncCoordinator;
		_statusTracker = statusTracker;
		_logger = logger.ForContext<PluginIntegration>();

		_lanSyncCoordinator.OnPendingConflictsChanged = ((IHostSessionBridge)this).ReportPendingConflicts;
		_lanSyncCoordinator.OnIncomingSyncCompleted = HandleIncomingSyncNotificationAsync;
		_lanSyncCoordinator.ConfirmDestructiveChangesAsync = RequestDestructiveSyncConfirmationAsync;

		Actions =
		[
			new CreatePreChangeSnapshotAction(hostStateAdapter, this, logger),
			new PushGitHubBackupAction(gitHubCoordinator, this, statusTracker, logger),
			new RestoreGitHubBackupAction(restoreCoordinator, this, logger),
			new PushGoogleDriveBackupAction(driveCoordinator, this, statusTracker, logger),
			new RestoreGoogleDriveBackupAction(driveProvider, driveCredentials, restoreCoordinator, this, logger),
			new SyncWithLanPeerAction(lanSyncCoordinator, lanPeerCredentials, this, statusTracker, logger),
			new ResolveSyncConflictAction(lanSyncCoordinator, syncConflictStore, this, logger),
			new RollbackLatestSnapshotAction(hostStateAdapter, snapshotStore, statusTracker, this, logger),
			new RenameLocalMachineAction(peerIdentityStore, discoveryService, logger),
			new ManageLanNetworkAccessAction(lanSecurityPolicy, discoveryService, lanPeerTlsChannel, realtimeWatcher, this, logger),
		];
	}

	public IReadOnlyList<IActionDefinition> Actions { get; }

	public IReadOnlyList<VariableDefinition> Variables => VaultStatusVariables.Definitions;

	public ValueTask<VariableReading> ReadAsync(string localId, CancellationToken cancellationToken = default) =>
		ValueTask.FromResult(VaultStatusVariables.Read(localId, _statusTracker));

	public bool AllowsMultipleConfigurations => true;

	public bool RequiresConfiguration => false;

	public IConfigFlow CreateConfigFlow() =>
		new DeckSyncVaultConfigFlow(
			_gitHubProvider,
			_gitHubCredentials,
			_driveProvider,
			_driveCredentials,
			_peerIdentityStore,
			_lanPeerCredentials,
			_discoveryService,
			_lanSecurityPolicy,
			_liveMcpApplier,
			_localMcpCredentials);

	IIntegrationContext? IHostSessionBridge.CurrentContext
	{
		get
		{
			lock (_stateLock)
			{
				return _context;
			}
		}
	}

	/// <summary>
	/// Attaches the live host context for <see cref="MacroDeck.Sdk.Widgets.IWidgetApi.WidgetsChanged"/>
	/// real-time sync, loads saved configurations, and checks local Macro Deck API readiness.
	/// </summary>
	public async Task InitializeAsync(IIntegrationContext context)
	{
		ArgumentNullException.ThrowIfNull(context);

		lock (_stateLock)
		{
			_context = context;
		}

		_realtimeWatcher.AttachHostContext(context);
		_driveCredentials.AttachTokenPersistence(PersistGoogleDriveTokensAsync);
		await LoadBackupConfigsAsync(context.Config, CancellationToken.None).ConfigureAwait(false);
		await RefreshHostIssueAsync(CancellationToken.None).ConfigureAwait(false);
	}

	public Task ShutdownAsync()
	{
		lock (_stateLock)
		{
			_context = null;
		}

		_realtimeWatcher.DetachHostContext();
		_driveCredentials.AttachTokenPersistence(null);
		_gitHubCredentials.Clear();
		_driveCredentials.Clear();
		_lanPeerCredentials.Clear();
		_localMcpCredentials.Clear();
		return Task.CompletedTask;
	}

	public Task<ConfigEntryStatus> GetEntryStatusAsync(StoredConfigEntry entry, CancellationToken cancellationToken = default)
	{
		var gh = _gitHubCredentials.Current;
		if (gh is not null && gh.EntryId == entry.Id)
		{
			return Task.FromResult(ConfigEntryStatus.Connected);
		}

		var drive = _driveCredentials.Current;
		if (drive is not null && drive.EntryId == entry.Id)
		{
			return Task.FromResult(ConfigEntryStatus.Connected);
		}

		var peer = _lanPeerCredentials.FindByEntryId(entry.Id);
		if (peer is not null)
		{
			return Task.FromResult(ConfigEntryStatus.Connected);
		}

		var mcp = _localMcpCredentials.Current;
		if (mcp is not null && mcp.EntryId == entry.Id)
		{
			return Task.FromResult(ConfigEntryStatus.Connected);
		}

		return Task.FromResult(ConfigEntryStatus.Disconnected);
	}

	public async Task<bool> ReloadEntriesAsync(CancellationToken cancellationToken = default)
	{
		IIntegrationContext? context;
		lock (_stateLock)
		{
			context = _context;
		}

		if (context is null)
		{
			return false;
		}

		await LoadBackupConfigsAsync(context.Config, cancellationToken).ConfigureAwait(false);
		await RefreshHostIssueAsync(cancellationToken).ConfigureAwait(false);
		return true;
	}

	private async Task<bool> RequestDestructiveSyncConfirmationAsync(
		DestructiveSyncConfirmationRequest request,
		CancellationToken cancellationToken)
	{
		IIntegrationContext? context;
		lock (_stateLock)
		{
			context = _context;
		}

		if (context is null)
		{
			return false;
		}

		var details = FormatDestructiveSummary(request.OriginPeerId, request.Summary);
		using var dialogCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		dialogCts.CancelAfter(DestructiveConfirmTimeout);

		try
		{
			var result = await context.NotificationService.ShowForResultAsync(
				new NotificationOptions
				{
					Title = Strings.Notifications.DestructiveSyncConfirm.Title(),
					Message = details,
					Severity = NotificationSeverity.Warning,
					Popup = NotificationPopup.Dialog,
					Inbox = true,
					Dismissible = true,
					Duration = DestructiveConfirmTimeout,
					Target = NotificationTarget.AdminUi,
					Actions =
					[
						new NotificationAction
						{
							Id = DestructiveConfirmActionApply,
							Label = Strings.Notifications.DestructiveSyncConfirm.Apply(),
							Style = NotificationActionStyle.Danger,
						},
						new NotificationAction
						{
							Id = DestructiveConfirmActionKeep,
							Label = Strings.Notifications.DestructiveSyncConfirm.Keep(),
						},
					],
				},
				dialogCts.Token).ConfigureAwait(false);

			return result.CloseReason == NotificationCloseReason.Action
				&& string.Equals(result.ActionId, DestructiveConfirmActionApply, StringComparison.Ordinal);
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			throw;
		}
		catch (Exception ex) when (ex is OperationCanceledException or HostInvocationException or NotificationException or InvalidOperationException or NotSupportedException)
		{
			_logger.Information(
				"Destructive LAN sync confirmation from {OriginPeerId} was not approved ({ErrorType}); quarantining changes.",
				request.OriginPeerId,
				ex.GetType().Name);
			return false;
		}
	}

	private static LocalizedText FormatDestructiveSummary(string originPeerId, DestructiveChangeSummary summary)
	{
		var parts = new List<string>();
		var updatedEntities = summary.UpdatedProfiles + summary.UpdatedFolders + summary.UpdatedWidgets + summary.UpdatedVariables;
		if (updatedEntities > 0)
		{
			parts.Add(string.Create(CultureInfo.InvariantCulture, $"{updatedEntities} update(s)"));
		}

		if (summary.DeletedItems > 0)
		{
			parts.Add(string.Create(CultureInfo.InvariantCulture, $"{summary.DeletedItems} delete(s)"));
		}

		if (summary.ScriptChanges > 0)
		{
			parts.Add(string.Create(CultureInfo.InvariantCulture, $"{summary.ScriptChanges} script(s)"));
		}

		if (summary.AutomationChanges > 0)
		{
			parts.Add(string.Create(CultureInfo.InvariantCulture, $"{summary.AutomationChanges} automation(s)"));
		}

		var sb = new StringBuilder();
		sb.Append(originPeerId);
		sb.Append(": ");
		sb.Append(parts.Count > 0 ? string.Join(", ", parts) : "changes");

		if (summary.SampleNames.Count > 0)
		{
			sb.Append(" (");
			sb.Append(string.Join(", ", summary.SampleNames));
			sb.Append(')');
		}

		sb.Append(". Apply these changes or keep local and review later?");
		var literal = sb.ToString();
		return literal.Length > 980 ? literal[..980] : literal;
	}

	private async Task PersistGoogleDriveTokensAsync(
		Guid entryId,
		string accessToken,
		string? refreshToken,
		DateTimeOffset expiresAtUtc,
		CancellationToken cancellationToken)
	{
		IIntegrationContext? context;
		lock (_stateLock)
		{
			context = _context;
		}

		if (context is null)
		{
			return;
		}

		try
		{
			await context.Config
				.SetSecretAsync(entryId, GoogleDriveBackupConfigFlow.AccessTokenField, accessToken, cancellationToken)
				.ConfigureAwait(false);

			if (!string.IsNullOrWhiteSpace(refreshToken))
			{
				await context.Config
					.SetSecretAsync(entryId, GoogleDriveBackupConfigFlow.RefreshTokenField, refreshToken, cancellationToken)
					.ConfigureAwait(false);
			}

			await context.Config
				.SetStringAsync(
					entryId,
					GoogleDriveBackupConfigFlow.AccessTokenExpiresAtUtcField,
					expiresAtUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
					cancellationToken)
				.ConfigureAwait(false);
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			throw;
		}
		catch (Exception ex) when (ex is HostInvocationException or KeyNotFoundException or InvalidOperationException)
		{
			_logger.Warning(
				"Could not persist rotated Google Drive OAuth token to host config ({ErrorType}); retaining refreshed token in memory.",
				ex.GetType().Name);
		}
	}

	private async Task LoadBackupConfigsAsync(IIntegrationConfig config, CancellationToken cancellationToken)
	{
		var entries = await config.GetEntriesAsync(cancellationToken).ConfigureAwait(false);
		GitHubBackupConfigSnapshot? loadedGitHub = null;
		GoogleDriveBackupConfigSnapshot? loadedDrive = null;
		LocalMcpConfigSnapshot? loadedLocalMcp = null;
		var loadedLanPeers = new List<LanPeerConfigSnapshot>();

		foreach (var entry in entries)
		{
			var targetType = await config.GetStringAsync(entry.Id, DeckSyncVaultConfigFlow.TargetTypeField, cancellationToken)
				.ConfigureAwait(false);

			if (string.Equals(targetType, GoogleDriveBackupStoreProvider.GoogleDriveProviderId, StringComparison.OrdinalIgnoreCase))
			{
				loadedDrive ??= await TryLoadGoogleDriveEntryAsync(config, entry.Id, cancellationToken).ConfigureAwait(false);
				continue;
			}

			if (string.Equals(targetType, LanPeerConfigFlow.TargetTypeValue, StringComparison.OrdinalIgnoreCase))
			{
				var loadedPeer = await TryLoadLanPeerEntryAsync(config, entry.Id, cancellationToken).ConfigureAwait(false);
				if (loadedPeer is not null)
				{
					loadedLanPeers.Add(loadedPeer);
				}

				continue;
			}

			if (string.Equals(targetType, LocalMcpConfigFlow.TargetTypeValue, StringComparison.OrdinalIgnoreCase))
			{
				loadedLocalMcp ??= await TryLoadLocalMcpEntryAsync(config, entry.Id, cancellationToken).ConfigureAwait(false);
				continue;
			}

			loadedGitHub ??= await TryLoadGitHubEntryAsync(config, entry.Id, cancellationToken).ConfigureAwait(false);
		}

		if (loadedGitHub is not null)
		{
			_gitHubCredentials.Update(loadedGitHub);
		}
		else
		{
			_gitHubCredentials.Clear();
		}

		if (loadedDrive is not null)
		{
			_driveCredentials.Update(loadedDrive);
		}
		else
		{
			_driveCredentials.Clear();
		}

		if (loadedLocalMcp is not null)
		{
			_localMcpCredentials.Update(loadedLocalMcp);
		}
		else
		{
			_localMcpCredentials.Clear();
		}

		_lanPeerCredentials.ReplaceAll(loadedLanPeers);

		if (loadedLanPeers.Count > 0 && _realtimeWatcher.IsWatching && _localMcpCredentials.IsConfigured)
		{
			_realtimeWatcher.ScheduleSync("config-reloaded");
		}
	}

	private static async Task<LocalMcpConfigSnapshot?> TryLoadLocalMcpEntryAsync(
		IIntegrationConfig config,
		Guid entryId,
		CancellationToken cancellationToken)
	{
		var rawEndpoint = await config.GetStringAsync(entryId, LocalMcpConfigFlow.EndpointUrlField, cancellationToken).ConfigureAwait(false);
		var token = await config.GetSecretAsync(entryId, LocalMcpConfigFlow.AccessTokenField, cancellationToken).ConfigureAwait(false);

		if (!LocalMcpCredentials.TryParseLoopbackEndpoint(rawEndpoint, out var endpointUri)
			|| !LocalMcpCredentials.IsValidTokenFormat(token))
		{
			return null;
		}

		return new LocalMcpConfigSnapshot(entryId, endpointUri, token!.Trim());
	}

	private static async Task<LanPeerConfigSnapshot?> TryLoadLanPeerEntryAsync(
		IIntegrationConfig config,
		Guid entryId,
		CancellationToken cancellationToken)
	{
		var peerId = await config.GetStringAsync(entryId, LanPeerConfigFlow.PeerIdField, cancellationToken).ConfigureAwait(false);
		var rawEndpoint = await config.GetStringAsync(entryId, LanPeerConfigFlow.PeerEndpointField, cancellationToken).ConfigureAwait(false);
		var rawFingerprint = await config.GetStringAsync(entryId, LanPeerConfigFlow.PinnedFingerprintField, cancellationToken).ConfigureAwait(false);

		if (string.IsNullOrWhiteSpace(peerId)
			|| !LanPeerCredentials.TryParseEndpoint(rawEndpoint, out var host, out var port)
			|| !LanPeerCredentials.TryNormalizeFingerprint(rawFingerprint, out var normalizedFingerprint))
		{
			return null;
		}

		var rawOrigin = await config.GetStringAsync(entryId, LanPeerConfigFlow.OriginHostIdField, cancellationToken).ConfigureAwait(false);
		return new LanPeerConfigSnapshot(
			EntryId: entryId,
			PeerId: peerId.Trim(),
			PeerHost: host,
			PeerPort: port,
			PinnedCertificateSha256: normalizedFingerprint,
			OriginHostId: GitHubBackupCredentials.ResolveOriginHostId(rawOrigin));
	}

	private static async Task<GitHubBackupConfigSnapshot?> TryLoadGitHubEntryAsync(
		IIntegrationConfig config,
		Guid entryId,
		CancellationToken cancellationToken)
	{
		var rawRepo = await config.GetStringAsync(entryId, GitHubBackupConfigFlow.RepositoryField, cancellationToken).ConfigureAwait(false);
		if (!GitHubBackupCredentials.TryParseOwnerRepository(rawRepo, out var owner, out var repository))
		{
			return null;
		}

		var rawBranch = await config.GetStringAsync(entryId, GitHubBackupConfigFlow.BranchField, cancellationToken).ConfigureAwait(false);
		var branch = GitHubBackupCredentials.TryNormalizeBranch(rawBranch, out var normalizedBranch)
			? normalizedBranch
			: GitHubBackupCredentials.DefaultBranch;

		var rawPrefix = await config.GetStringAsync(entryId, GitHubBackupConfigFlow.PathPrefixField, cancellationToken).ConfigureAwait(false);
		var pathPrefix = GitHubBackupCredentials.TryNormalizePathPrefix(rawPrefix, out var normalizedPrefix)
			? normalizedPrefix
			: GitHubBackupCredentials.DefaultPathPrefix;

		var rawOrigin = await config.GetStringAsync(entryId, GitHubBackupConfigFlow.OriginHostIdField, cancellationToken).ConfigureAwait(false);
		var originHostId = GitHubBackupCredentials.ResolveOriginHostId(rawOrigin);

		var token = await config.GetSecretAsync(entryId, GitHubBackupConfigFlow.PersonalAccessTokenField, cancellationToken).ConfigureAwait(false);
		var recoveryKey = await config.GetSecretAsync(entryId, GitHubBackupConfigFlow.OwnerRecoveryKeyField, cancellationToken).ConfigureAwait(false);

		if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(recoveryKey))
		{
			return null;
		}

		return new GitHubBackupConfigSnapshot(
			EntryId: entryId,
			Owner: owner,
			Repository: repository,
			Branch: branch,
			PathPrefix: pathPrefix,
			OriginHostId: originHostId,
			PersonalAccessToken: token,
			OwnerRecoveryKey: recoveryKey);
	}

	private static async Task<GoogleDriveBackupConfigSnapshot?> TryLoadGoogleDriveEntryAsync(
		IIntegrationConfig config,
		Guid entryId,
		CancellationToken cancellationToken)
	{
		var rawClientId = await config.GetStringAsync(entryId, GoogleDriveBackupConfigFlow.ClientIdField, cancellationToken).ConfigureAwait(false);
		if (!GoogleDriveBackupCredentials.TryValidateClientId(rawClientId, out var clientId))
		{
			return null;
		}

		var rawFolder = await config.GetStringAsync(entryId, GoogleDriveBackupConfigFlow.FolderNameField, cancellationToken).ConfigureAwait(false);
		var folderName = GoogleDriveBackupCredentials.TryNormalizeFolderName(rawFolder, out var normalizedFolder)
			? normalizedFolder
			: GoogleDriveBackupCredentials.DefaultFolderName;

		var rawOrigin = await config.GetStringAsync(entryId, GoogleDriveBackupConfigFlow.OriginHostIdField, cancellationToken).ConfigureAwait(false);
		var originHostId = GitHubBackupCredentials.ResolveOriginHostId(rawOrigin);

		var expiresRaw = await config.GetStringAsync(entryId, GoogleDriveBackupConfigFlow.AccessTokenExpiresAtUtcField, cancellationToken).ConfigureAwait(false);
		var expiresAtUtc = DateTimeOffset.TryParse(expiresRaw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsedExpires)
			? parsedExpires.ToUniversalTime()
			: DateTimeOffset.MinValue;

		var clientSecret = await config.GetSecretAsync(entryId, GoogleDriveBackupConfigFlow.ClientSecretField, cancellationToken).ConfigureAwait(false);
		var accessToken = await config.GetSecretAsync(entryId, GoogleDriveBackupConfigFlow.AccessTokenField, cancellationToken).ConfigureAwait(false);
		var refreshToken = await config.GetSecretAsync(entryId, GoogleDriveBackupConfigFlow.RefreshTokenField, cancellationToken).ConfigureAwait(false);
		var recoveryKey = await config.GetSecretAsync(entryId, GoogleDriveBackupConfigFlow.OwnerRecoveryKeyField, cancellationToken).ConfigureAwait(false);

		if (string.IsNullOrWhiteSpace(refreshToken) || string.IsNullOrWhiteSpace(recoveryKey))
		{
			return null;
		}

		return new GoogleDriveBackupConfigSnapshot(
			EntryId: entryId,
			ClientId: clientId,
			ClientSecret: string.IsNullOrWhiteSpace(clientSecret) ? null : clientSecret,
			AccessToken: accessToken ?? string.Empty,
			RefreshToken: refreshToken,
			AccessTokenExpiresAtUtc: expiresAtUtc,
			FolderName: folderName,
			OriginHostId: originHostId,
			OwnerRecoveryKey: recoveryKey);
	}

	public Task<IReadOnlyList<IntegrationIssue>> GetIssuesAsync(CancellationToken cancellationToken = default)
	{
		cancellationToken.ThrowIfCancellationRequested();

		IntegrationIssue[] snapshot;
		lock (_stateLock)
		{
			snapshot = _activeIssues.Values.ToArray();
		}

		IReadOnlyList<IntegrationIssue> result = snapshot;
		return Task.FromResult(result);
	}

	public async Task<IssueResolution> ResolveIssueAsync(string issueId, CancellationToken cancellationToken = default)
	{
		return issueId switch
		{
			LocalApiNotConfiguredIssueId or LocalApiUnavailableIssueId or HostVersionMismatchIssueId =>
				await RefreshHostIssueAsync(cancellationToken).ConfigureAwait(false),

			AuditLogFailedIssueId => ResolveAuditLogFailedIssue(),

			SyncConflictsPendingIssueId => IssueResolution.Ok(Strings.Issues.SyncConflictsPending.ResolvedHint()),

			_ => IssueResolution.Failed(Strings.Issues.UnknownIssue()),
		};
	}

	void IHostSessionBridge.ReportAuditLogFailure()
	{
		SetIssue(new IntegrationIssue
		{
			Id = AuditLogFailedIssueId,
			Title = Strings.Issues.AuditLogFailed.Title(),
			Description = Strings.Issues.AuditLogFailed.Description(),
			Severity = IntegrationIssueSeverity.Warning,
			ActionLabel = Strings.Issues.AuditLogFailed.ActionLabel(),
		});
	}

	void IHostSessionBridge.ClearAuditLogFailure() => RemoveIssue(AuditLogFailedIssueId);

	void IHostSessionBridge.ReportPendingConflicts(int openConflictCount)
	{
		_statusTracker.SetOpenConflictCount(openConflictCount);
		if (openConflictCount <= 0)
		{
			RemoveIssue(SyncConflictsPendingIssueId);
			return;
		}

		SetIssue(new IntegrationIssue
		{
			Id = SyncConflictsPendingIssueId,
			Title = Strings.Issues.SyncConflictsPending.Title(),
			Description = Strings.Issues.SyncConflictsPending.Description(),
			Severity = IntegrationIssueSeverity.Warning,
			ActionLabel = Strings.Issues.SyncConflictsPending.ActionLabel(),
		});
	}

	async Task IHostSessionBridge.NotifyUserAsync(
		LocalizedText title,
		LocalizedText message,
		NotificationSeverity severity,
		CancellationToken cancellationToken)
	{
		IIntegrationContext? context;
		lock (_stateLock)
		{
			context = _context;
		}

		if (context is null)
		{
			return;
		}

		try
		{
			using var toastCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
			toastCts.CancelAfter(TimeSpan.FromSeconds(2));
			await context.NotificationService.ShowAsync(
				new NotificationOptions
				{
					Title = title,
					Message = message,
					Severity = severity,
					Popup = NotificationPopup.Toast,
					Inbox = true,
					Target = NotificationTarget.AdminUi,
				},
				toastCts.Token).ConfigureAwait(false);
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			throw;
		}
		catch (Exception ex) when (ex is OperationCanceledException or HostInvocationException or NotificationException or InvalidOperationException or NotSupportedException)
		{
			_logger.Debug("Host notification toast unavailable ({ErrorType}); continuing silently.", ex.GetType().Name);
		}
	}

	private Task HandleIncomingSyncNotificationAsync(string originPeerId, int appliedCount, int conflictCount, bool appliedLive)
	{
		LocalizedText message = $"{originPeerId}: {appliedCount} applied live, {conflictCount} pending review";
		var severity = conflictCount > 0 ? NotificationSeverity.Warning : NotificationSeverity.Success;
		return ((IHostSessionBridge)this).NotifyUserAsync(Strings.Notifications.LanSyncTitle(), message, severity);
	}

	private IssueResolution ResolveAuditLogFailedIssue()
	{
		RemoveIssue(AuditLogFailedIssueId);
		return IssueResolution.Ok();
	}

	private async Task<IssueResolution> RefreshHostIssueAsync(CancellationToken cancellationToken)
	{
		try
		{
			await _hostStateAdapter.InspectHostAsync(cancellationToken).ConfigureAwait(false);
			_statusTracker.SetHostReady(true);
			RemoveIssue(LocalApiNotConfiguredIssueId);
			RemoveIssue(LocalApiUnavailableIssueId);
			RemoveIssue(HostVersionMismatchIssueId);
			return IssueResolution.Ok();
		}
		catch (HostApiNotConfiguredException)
		{
			_statusTracker.SetHostReady(false);
			RemoveIssue(LocalApiUnavailableIssueId);
			RemoveIssue(HostVersionMismatchIssueId);
			SetIssue(new IntegrationIssue
			{
				Id = LocalApiNotConfiguredIssueId,
				Title = Strings.Issues.LocalApiNotConfigured.Title(),
				Description = Strings.Issues.LocalApiNotConfigured.Description(),
				Severity = IntegrationIssueSeverity.Warning,
				ActionLabel = Strings.Issues.RecheckHost(),
			});
			return IssueResolution.Failed(Strings.Errors.LocalApiNotConfigured());
		}
		catch (HostApiUnavailableException ex)
		{
			_statusTracker.SetHostReady(false);
			_logger.Warning("Macro Deck local API is currently unavailable: {Message}", ex.Message);
			RemoveIssue(LocalApiNotConfiguredIssueId);
			RemoveIssue(HostVersionMismatchIssueId);
			SetIssue(new IntegrationIssue
			{
				Id = LocalApiUnavailableIssueId,
				Title = Strings.Issues.LocalApiUnavailable.Title(),
				Description = Strings.Issues.LocalApiUnavailable.Description(),
				Severity = IntegrationIssueSeverity.Warning,
				ActionLabel = Strings.Issues.RecheckHost(),
			});
			return IssueResolution.Failed(Strings.Errors.LocalApiUnavailable());
		}
		catch (HostVersionMismatchException ex)
		{
			_statusTracker.SetHostReady(false);
			_logger.Error("Macro Deck local API contract version mismatch: {Message}", ex.Message);
			RemoveIssue(LocalApiNotConfiguredIssueId);
			RemoveIssue(LocalApiUnavailableIssueId);
			SetIssue(new IntegrationIssue
			{
				Id = HostVersionMismatchIssueId,
				Title = Strings.Issues.HostVersionMismatch.Title(),
				Description = Strings.Issues.HostVersionMismatch.Description(),
				Severity = IntegrationIssueSeverity.Error,
				ActionLabel = Strings.Issues.RecheckHost(),
			});
			return IssueResolution.Failed(Strings.Errors.HostVersionMismatch());
		}
	}

	private void SetIssue(IntegrationIssue issue)
	{
		lock (_stateLock)
		{
			_activeIssues[issue.Id] = issue;
		}
	}

	private void RemoveIssue(string issueId)
	{
		lock (_stateLock)
		{
			_activeIssues.Remove(issueId);
		}
	}
}
