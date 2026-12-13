using MacroDeck.Sdk.Variables;

namespace DeckSyncVault.Plugin.Integration;

/// <summary>
/// Secret-free Macro Deck status variables exposing live Deck Sync Vault health, targets, conflicts,
/// local snapshot inventory, and OKR-1 latency / CM-1 loop suppression metrics (E05-REQ-01, INV-4).
/// </summary>
public static class VaultStatusVariables
{
	public const string HostReadyId = "host-ready";
	public const string GitHubConfiguredId = "github-configured";
	public const string DriveConfiguredId = "drive-configured";
	public const string LanPeerPairedId = "lan-peer-paired";
	public const string OpenConflictsId = "open-conflicts";
	public const string LocalSnapshotsId = "local-snapshots";
	public const string SuppressedLoopsId = "suppressed-loops";
	public const string LastSyncLatencyMsId = "last-sync-latency-ms";
	public const string LastBackupUtcId = "last-backup-utc";
	public const string LastOperationId = "last-operation";

	private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(5);

	public static IReadOnlyList<VariableDefinition> Definitions { get; } =
	[
		VariableDefinition.Eager("dsv_host_ready", VariableType.Boolean, refreshInterval: RefreshInterval) with
		{
			Id = HostReadyId,
			DisplayName = Strings.Variables.HostReady.Name(),
			Description = Strings.Variables.HostReady.Description(),
		},
		VariableDefinition.Eager("dsv_github_configured", VariableType.Boolean, refreshInterval: RefreshInterval) with
		{
			Id = GitHubConfiguredId,
			DisplayName = Strings.Variables.GitHubConfigured.Name(),
			Description = Strings.Variables.GitHubConfigured.Description(),
		},
		VariableDefinition.Eager("dsv_drive_configured", VariableType.Boolean, refreshInterval: RefreshInterval) with
		{
			Id = DriveConfiguredId,
			DisplayName = Strings.Variables.DriveConfigured.Name(),
			Description = Strings.Variables.DriveConfigured.Description(),
		},
		VariableDefinition.Eager("dsv_lan_peer_paired", VariableType.Boolean, refreshInterval: RefreshInterval) with
		{
			Id = LanPeerPairedId,
			DisplayName = Strings.Variables.LanPeerPaired.Name(),
			Description = Strings.Variables.LanPeerPaired.Description(),
		},
		VariableDefinition.Eager("dsv_open_conflicts", VariableType.Numeric, decimalPlaces: 0, refreshInterval: RefreshInterval) with
		{
			Id = OpenConflictsId,
			DisplayName = Strings.Variables.OpenConflicts.Name(),
			Description = Strings.Variables.OpenConflicts.Description(),
		},
		VariableDefinition.Eager("dsv_local_snapshots", VariableType.Numeric, decimalPlaces: 0, refreshInterval: RefreshInterval) with
		{
			Id = LocalSnapshotsId,
			DisplayName = Strings.Variables.LocalSnapshots.Name(),
			Description = Strings.Variables.LocalSnapshots.Description(),
		},
		VariableDefinition.Eager("dsv_suppressed_loops", VariableType.Numeric, decimalPlaces: 0, refreshInterval: RefreshInterval) with
		{
			Id = SuppressedLoopsId,
			DisplayName = Strings.Variables.SuppressedLoops.Name(),
			Description = Strings.Variables.SuppressedLoops.Description(),
		},
		VariableDefinition.Eager("dsv_last_sync_latency_ms", VariableType.Numeric, decimalPlaces: 0, refreshInterval: RefreshInterval) with
		{
			Id = LastSyncLatencyMsId,
			DisplayName = Strings.Variables.LastSyncLatencyMs.Name(),
			Description = Strings.Variables.LastSyncLatencyMs.Description(),
			Unit = "ms",
		},
		VariableDefinition.Eager("dsv_last_backup_utc", VariableType.Text, refreshInterval: RefreshInterval) with
		{
			Id = LastBackupUtcId,
			DisplayName = Strings.Variables.LastBackupUtc.Name(),
			Description = Strings.Variables.LastBackupUtc.Description(),
		},
		VariableDefinition.Eager("dsv_last_operation", VariableType.Text, refreshInterval: RefreshInterval) with
		{
			Id = LastOperationId,
			DisplayName = Strings.Variables.LastOperation.Name(),
			Description = Strings.Variables.LastOperation.Description(),
		},
	];

	public static VariableReading Read(string localId, VaultStatusTracker tracker) => localId switch
	{
		HostReadyId => VariableReading.Of(tracker.HostReady),
		GitHubConfiguredId => VariableReading.Of(tracker.GitHubConfigured),
		DriveConfiguredId => VariableReading.Of(tracker.GoogleDriveConfigured),
		LanPeerPairedId => VariableReading.Of(tracker.LanPeerPaired),
		OpenConflictsId => VariableReading.Of(tracker.OpenConflictCount),
		LocalSnapshotsId => VariableReading.Of(tracker.LocalSnapshotCount),
		SuppressedLoopsId => VariableReading.Of(tracker.SuppressedLoopCount),
		LastSyncLatencyMsId => VariableReading.Of(Math.Round(tracker.LastSyncLatencyMs)),
		LastBackupUtcId => VariableReading.Of(tracker.LastBackupUtcText),
		LastOperationId => VariableReading.Of(tracker.LastOperation),
		_ => VariableReading.Unavailable,
	};
}
