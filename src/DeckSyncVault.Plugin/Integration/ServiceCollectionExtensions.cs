using DeckSyncVault.Plugin.Backups;
using DeckSyncVault.Plugin.HostStorage;
using DeckSyncVault.Plugin.LanSync;
using DeckSyncVault.Plugin.Snapshots;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace DeckSyncVault.Plugin.Integration;

/// <summary>
/// Dependency injection registration helpers for Deck Sync Vault host storage, snapshot, backup, and LAN sync services.
/// </summary>
public static class ServiceCollectionExtensions
{
	/// <summary>
	/// Registers host path resolution, schema guard, pre-change snapshot storage, audit telemetry,
	/// staged atomic apply coordination, <see cref="HostStateAdapter"/>, canonical encrypted snapshot services,
	/// private GitHub and Google Drive backup providers, and the mutual-TLS LAN sync engine.
	/// </summary>
	public static IServiceCollection AddDeckSyncVaultHostStorage(
		this IServiceCollection services,
		Action<HostStorageOptions>? configure = null,
		Action<GitHubBackupOptions>? configureGitHub = null,
		Action<GoogleDriveBackupOptions>? configureGoogleDrive = null,
		Action<LanSyncOptions>? configureLanSync = null)
	{
		ArgumentNullException.ThrowIfNull(services);

		services.AddOptions<HostStorageOptions>();
		if (configure is not null)
		{
			services.Configure(configure);
		}

		services.AddOptions<GitHubBackupOptions>();
		if (configureGitHub is not null)
		{
			services.Configure(configureGitHub);
		}

		services.AddOptions<GoogleDriveBackupOptions>();
		if (configureGoogleDrive is not null)
		{
			services.Configure(configureGoogleDrive);
		}

		services.AddOptions<LanSyncOptions>();
		if (configureLanSync is not null)
		{
			services.Configure(configureLanSync);
		}

		services.AddHttpClient(GitHubBackupOptions.HttpClientName)
			.ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
			{
				AllowAutoRedirect = false,
				PooledConnectionLifetime = TimeSpan.FromMinutes(5),
			});

		services.AddHttpClient(GoogleDriveBackupOptions.HttpClientName)
			.ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
			{
				AllowAutoRedirect = false,
				PooledConnectionLifetime = TimeSpan.FromMinutes(5),
			});

		services.AddHttpClient(LocalMcpCredentials.HttpClientName)
			.ConfigureHttpClient(static c => c.Timeout = TimeSpan.FromSeconds(15))
			.ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
			{
				AllowAutoRedirect = false,
				UseProxy = false,
				PooledConnectionLifetime = TimeSpan.FromMinutes(2),
			});

		services.TryAddSingleton(TimeProvider.System);
		services.TryAddSingleton<HostPathResolver>();
		services.TryAddSingleton<PreChangeSnapshotStore>();
		services.TryAddSingleton<SyncAuditLogger>();
		services.TryAddSingleton<LocalMcpCredentials>();
		services.TryAddSingleton<LiveMcpDeckApplier>();
		services.TryAddSingleton<HostStateAdapter>();
		services.TryAddSingleton<CanonicalSnapshotPackager>();
		services.TryAddSingleton<SnapshotEnvelopeCipher>();
		services.TryAddSingleton<GitHubBackupCredentials>();
		services.TryAddSingleton<GitHubBackupStoreProvider>();
		services.TryAddSingleton<IBackupStoreProvider>(static sp => sp.GetRequiredService<GitHubBackupStoreProvider>());
		services.TryAddSingleton<GitHubBackupCoordinator>();
		services.TryAddSingleton<GoogleDriveBackupCredentials>();
		services.TryAddSingleton<GoogleDriveBackupStoreProvider>();
		services.TryAddSingleton<GoogleDriveBackupCoordinator>();
		services.TryAddSingleton<BackupRestoreCoordinator>();
		services.TryAddSingleton<SyncConflictStore>();
		services.TryAddSingleton<PeerIdentityStore>();
		services.TryAddSingleton<LanSecurityPolicyStore>();
		services.TryAddSingleton<LanPeerCredentials>();
		services.TryAddSingleton<LanPeerDiscoveryService>();
		services.TryAddSingleton<LanPeerTlsChannel>();
		services.TryAddSingleton<LoopSuppressionTracker>();
		services.TryAddSingleton<LanSyncCoordinator>();
		services.TryAddSingleton<VaultStatusTracker>();
		services.TryAddSingleton<LanRealtimeSyncWatcher>();
		services.AddHostedService<LanSyncHostedService>();

		return services;
	}
}
