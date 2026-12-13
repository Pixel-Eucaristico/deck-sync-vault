using System.Globalization;
using DeckSyncVault.Plugin.Backups;
using DeckSyncVault.Plugin.HostStorage;
using DeckSyncVault.Plugin.LanSync;
using MacroDeck.Plugin.Hosting.Transport;
using MacroDeck.Sdk;
using MacroDeck.Sdk.Actions;
using MacroDeck.Sdk.ConfigFlow;
using MacroDeck.Sdk.Issues;
using MacroDeck.Sdk.Variables;
using Serilog;

namespace DeckSyncVault.Plugin.Integration;

/// <summary>
/// Deck Sync Vault plugin integration entrypoint, exposing host diagnostics, snapshot capture,
/// startup interrupted-apply recovery, atomic test-button apply, and private GitHub encrypted backup.
/// </summary>
public sealed class PluginIntegration :
	IPluginIntegration,
	IConfigFlowProvider,
	IConfigEntryLifecycle,
	IIntegrationIssueProvider,
	IVariableProvider,
	IHostSessionBridge
{
	public const string HostDataMissingIssueId = "host-data-missing";
	public const string HostVersionMismatchIssueId = "host-version-mismatch";
	public const string HostRestartRequiredIssueId = "host-restart-required";
	public const string ApplyRollbackFailedIssueId = "apply-rollback-failed";
	public const string AuditLogFailedIssueId = "audit-log-failed";
	public const string SyncConflictsPendingIssueId = "sync-conflicts-pending";

	private readonly HostStateAdapter _hostStateAdapter;
	private readonly GitHubBackupStoreProvider _gitHubProvider;
	private readonly GitHubBackupCredentials _gitHubCredentials;
	private readonly GoogleDriveBackupStoreProvider _driveProvider;
	private readonly GoogleDriveBackupCredentials _driveCredentials;
	private readonly PeerIdentityStore _peerIdentityStore;
	private readonly LanPeerCredentials _lanPeerCredentials;
	private readonly LanPeerDiscoveryService _discoveryService;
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
		_lanSyncCoordinator = lanSyncCoordinator;
		_statusTracker = statusTracker;
		_logger = logger.ForContext<PluginIntegration>();

		_lanSyncCoordinator.OnPendingConflictsChanged = ((IHostSessionBridge)this).ReportPendingConflicts;
		_lanSyncCoordinator.OnRemoteApplyRestartRequired = ((IHostSessionBridge)this).ReportRestartRequired;

		Actions =
		[
			new CreatePreChangeSnapshotAction(hostStateAdapter, this, logger),
			new ApplyTestButtonAction(hostStateAdapter, this, logger),
			new PushGitHubBackupAction(gitHubCoordinator, this, statusTracker, logger),
			new RestoreGitHubBackupAction(restoreCoordinator, this, logger),
			new PushGoogleDriveBackupAction(driveCoordinator, this, statusTracker, logger),
			new RestoreGoogleDriveBackupAction(driveProvider, driveCredentials, restoreCoordinator, this, logger),
			new SyncWithLanPeerAction(lanSyncCoordinator, this, statusTracker, logger),
			new ResolveSyncConflictAction(lanSyncCoordinator, this, logger),
			new RollbackLatestSnapshotAction(hostStateAdapter, snapshotStore, statusTracker, this, logger),
			new RenameLocalMachineAction(peerIdentityStore, discoveryService, logger),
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
			_discoveryService);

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
	/// Captures the live host context, recovers any incomplete apply journals from prior crashes (INV-3),
	/// and inspects the local Macro Deck host layout and schema baseline (INV-5).
	/// </summary>
	public async Task InitializeAsync(IIntegrationContext context)
	{
		ArgumentNullException.ThrowIfNull(context);

		lock (_stateLock)
		{
			_context = context;
		}

		_driveCredentials.AttachTokenPersistence(PersistGoogleDriveTokensAsync);
		await LoadBackupConfigsAsync(context.Config, CancellationToken.None).ConfigureAwait(false);
		await RecoverInterruptedAppliesOnStartupAsync(CancellationToken.None).ConfigureAwait(false);
		await RefreshHostIssueAsync(CancellationToken.None).ConfigureAwait(false);
	}

	public Task ShutdownAsync()
	{
		lock (_stateLock)
		{
			_context = null;
		}

		_driveCredentials.AttachTokenPersistence(null);
		_gitHubCredentials.Clear();
		_driveCredentials.Clear();
		_lanPeerCredentials.Clear();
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
		return true;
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

		_lanPeerCredentials.ReplaceAll(loadedLanPeers);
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
			HostDataMissingIssueId or HostVersionMismatchIssueId =>
				await RefreshHostIssueAsync(cancellationToken).ConfigureAwait(false),

			HostRestartRequiredIssueId => ResolveRestartRequiredIssue(),

			ApplyRollbackFailedIssueId =>
				await RetryInterruptedApplyRecoveryAsync(cancellationToken).ConfigureAwait(false),

			AuditLogFailedIssueId => ResolveAuditLogFailedIssue(),

			SyncConflictsPendingIssueId => IssueResolution.Ok(Strings.Issues.SyncConflictsPending.ResolvedHint()),

			_ => IssueResolution.Failed(Strings.Issues.UnknownIssue()),
		};
	}

	void IHostSessionBridge.ReportRestartRequired(string applyId, string snapshotId)
	{
		_logger.Information(
			"Surfacing host-restart-required issue for apply {ApplyId} (snapshot {SnapshotId}) per AD-3.",
			applyId,
			snapshotId);

		SetIssue(new IntegrationIssue
		{
			Id = HostRestartRequiredIssueId,
			Title = Strings.Issues.HostRestartRequired.Title(),
			Description = Strings.Issues.HostRestartRequired.Description(),
			Severity = IntegrationIssueSeverity.Warning,
			ActionLabel = Strings.Issues.HostRestartRequired.ActionLabel(),
		});
	}

	void IHostSessionBridge.ClearRestartRequired() => RemoveIssue(HostRestartRequiredIssueId);

	void IHostSessionBridge.ReportRollbackFailure(string applyId, string snapshotId)
	{
		_logger.Error(
			"Surfacing apply-rollback-failed issue for apply {ApplyId} (snapshot {SnapshotId}).",
			applyId,
			snapshotId);

		SetIssue(CreateRollbackFailedIssue());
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

	private async Task RecoverInterruptedAppliesOnStartupAsync(CancellationToken cancellationToken)
	{
		var (recovery, anyAuditAttempted, allAuditWritesPersisted) = await _hostStateAdapter
			.RecoverInterruptedAppliesWithAuditAsync(cancellationToken)
			.ConfigureAwait(false);

		if (anyAuditAttempted)
		{
			if (!allAuditWritesPersisted)
			{
				((IHostSessionBridge)this).ReportAuditLogFailure();
			}
			else
			{
				RemoveIssue(AuditLogFailedIssueId);
			}
		}

		if (recovery.RecoveredCount > 0)
		{
			_logger.Information(
				"Startup recovery restored {RecoveredCount} interrupted deck apply transaction(s).",
				recovery.RecoveredCount);
		}

		if (recovery.FailedCount > 0)
		{
			_logger.Error(
				"Startup recovery failed for {FailedCount} interrupted deck apply transaction(s).",
				recovery.FailedCount);
			SetIssue(CreateRollbackFailedIssue());
		}
		else
		{
			RemoveIssue(ApplyRollbackFailedIssueId);
		}
	}

	private async Task<IssueResolution> RetryInterruptedApplyRecoveryAsync(CancellationToken cancellationToken)
	{
		var (recovery, anyAuditAttempted, allAuditWritesPersisted) = await _hostStateAdapter
			.RecoverInterruptedAppliesWithAuditAsync(cancellationToken)
			.ConfigureAwait(false);

		if (anyAuditAttempted)
		{
			if (!allAuditWritesPersisted)
			{
				((IHostSessionBridge)this).ReportAuditLogFailure();
			}
			else
			{
				RemoveIssue(AuditLogFailedIssueId);
			}
		}

		if (recovery.FailedCount > 0)
		{
			SetIssue(CreateRollbackFailedIssue());
			return IssueResolution.Failed(Strings.Issues.ApplyRollbackFailed.RetryFailed());
		}

		RemoveIssue(ApplyRollbackFailedIssueId);
		return IssueResolution.Ok();
	}

	private IssueResolution ResolveRestartRequiredIssue()
	{
		RemoveIssue(HostRestartRequiredIssueId);
		return IssueResolution.Ok(Strings.Issues.HostRestartRequired.ResolvedMessage());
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
			RemoveIssue(HostDataMissingIssueId);
			RemoveIssue(HostVersionMismatchIssueId);
			return IssueResolution.Ok();
		}
		catch (HostDataNotFoundException ex)
		{
			_statusTracker.SetHostReady(false);
			_logger.Warning("Macro Deck host data directory was not found: {Message}", ex.Message);
			RemoveIssue(HostVersionMismatchIssueId);
			SetIssue(new IntegrationIssue
			{
				Id = HostDataMissingIssueId,
				Title = Strings.Issues.HostDataMissing.Title(),
				Description = Strings.Issues.HostDataMissing.Description(),
				Severity = IntegrationIssueSeverity.Warning,
				ActionLabel = Strings.Issues.RecheckHost(),
			});
			return IssueResolution.Failed(Strings.Errors.HostDataMissing());
		}
		catch (HostVersionMismatchException ex)
		{
			_statusTracker.SetHostReady(false);
			_logger.Error("Macro Deck host version or schema guard failed: {Message}", ex.Message);
			RemoveIssue(HostDataMissingIssueId);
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

	private static IntegrationIssue CreateRollbackFailedIssue() => new()
	{
		Id = ApplyRollbackFailedIssueId,
		Title = Strings.Issues.ApplyRollbackFailed.Title(),
		Description = Strings.Issues.ApplyRollbackFailed.Description(),
		Severity = IntegrationIssueSeverity.Error,
		ActionLabel = Strings.Issues.ApplyRollbackFailed.ActionLabel(),
	};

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
