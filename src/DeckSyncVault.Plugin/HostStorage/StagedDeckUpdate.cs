namespace DeckSyncVault.Plugin.HostStorage;

/// <summary>
/// Observed host reload disposition after applying a deck update through the official local API.
/// </summary>
public enum ApplyReloadOutcome
{
	PendingHostCheck = 0,

	LiveReloaded = 1,

	RestartConfirmationRequired = 2,

	RolledBack = 3,

	NotApplicable = 4,
}

/// <summary>
/// Result returned after a snapshot-backed live apply via <c>macrodeck-mcp/1</c> completes.
/// </summary>
public sealed record DeckApplyResult(
	string ApplyId,
	string SnapshotId,
	string SnapshotDirectory,
	IReadOnlyList<string> AppliedRelativePaths,
	IReadOnlyList<string> BatchIds,
	DateTimeOffset ApplyStartedUtc,
	DateTimeOffset ApplyVerifiedUtc,
	double DurationMs,
	ApplyReloadOutcome ReloadOutcome,
	bool VerifiedZeroExclusions,
	bool AuditPersisted,
	string? AuditErrorMessage);

/// <summary>
/// Result returned after rolling back via official <c>macrodeck-mcp/1</c> <c>undo</c> or a verified
/// pre-change snapshot (INV-3).
/// </summary>
public sealed record SnapshotRestoreResult(
	string SnapshotId,
	int RestoredItemCount,
	int DeletedOrphanedItemCount,
	IReadOnlyList<string> AppliedBatchIds,
	bool UsedOfficialUndo,
	bool VerifiedZeroExclusions);
