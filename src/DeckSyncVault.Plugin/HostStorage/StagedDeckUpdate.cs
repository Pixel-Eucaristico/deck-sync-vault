using System.Text;

namespace DeckSyncVault.Plugin.HostStorage;

/// <summary>
/// Describes a single file creation, replacement, or deletion inside Macro Deck's syncable <c>data/</c> folder.
/// </summary>
public sealed record StagedFileChange(
	string RelativePathUnderData,
	ReadOnlyMemory<byte>? Content,
	bool Delete = false)
{
	private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

	/// <summary>
	/// Creates a UTF-8 file write change targeting a syncable path under <c>data/</c>.
	/// </summary>
	public static StagedFileChange WriteUtf8(string relativePathUnderData, string content)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(relativePathUnderData);
		ArgumentNullException.ThrowIfNull(content);
		return new StagedFileChange(relativePathUnderData, Utf8NoBom.GetBytes(content), Delete: false);
	}

	/// <summary>
	/// Creates a binary file write change targeting a syncable path under <c>data/</c>.
	/// </summary>
	public static StagedFileChange WriteBytes(string relativePathUnderData, ReadOnlyMemory<byte> content)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(relativePathUnderData);
		return new StagedFileChange(relativePathUnderData, content, Delete: false);
	}

	/// <summary>
	/// Creates a file deletion change targeting a syncable path under <c>data/</c>.
	/// </summary>
	public static StagedFileChange DeleteFile(string relativePathUnderData)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(relativePathUnderData);
		return new StagedFileChange(relativePathUnderData, Content: null, Delete: true);
	}
}

/// <summary>
/// Batch of syncable file mutations to commit atomically against Macro Deck's <c>data/</c> directory.
/// </summary>
public sealed record StagedDeckUpdateRequest(
	IReadOnlyList<StagedFileChange> Changes,
	string? Reason = null,
	string? OriginTag = null);

/// <summary>
/// Observed host reload disposition after committing a staged deck update (AD-3, OQ-1).
/// </summary>
public enum ApplyReloadOutcome
{
	/// <summary>
	/// Host reload status has not been probed yet.
	/// </summary>
	PendingHostCheck = 0,

	/// <summary>
	/// The running Macro Deck host reflected the committed deck change without a restart.
	/// </summary>
	LiveReloaded = 1,

	/// <summary>
	/// The update committed on disk, and the owner must confirm a host restart to display it (AD-3).
	/// </summary>
	RestartConfirmationRequired = 2,

	/// <summary>
	/// The update failed and was restored to its pre-change snapshot (INV-3).
	/// </summary>
	RolledBack = 3,

	/// <summary>
	/// Reload check does not apply to this operation.
	/// </summary>
	NotApplicable = 4,
}

/// <summary>
/// Result returned after a schema-verified, snapshot-backed atomic apply completes.
/// </summary>
public sealed record DeckApplyResult(
	string ApplyId,
	string SnapshotId,
	string SnapshotDirectory,
	IReadOnlyList<string> AppliedRelativePaths,
	DateTimeOffset ApplyStartedUtc,
	DateTimeOffset ApplyVerifiedUtc,
	double DurationMs,
	ApplyReloadOutcome ReloadOutcome,
	bool VerifiedZeroExclusions,
	bool AuditPersisted,
	string? AuditErrorMessage);

/// <summary>
/// Result returned after restoring syncable host files from a verified pre-change snapshot (INV-3).
/// </summary>
public sealed record SnapshotRestoreResult(
	string SnapshotId,
	int RestoredFileCount,
	int DeletedOrphanedFileCount,
	bool VerifiedZeroExclusions);

/// <summary>
/// Result returned after startup recovery inspects and resolves incomplete apply journals.
/// </summary>
public sealed record InterruptedApplyRecoveryResult(
	int RecoveredCount,
	int FailedCount,
	IReadOnlyList<string> RecoveredApplyIds,
	IReadOnlyList<string> FailedApplyIds,
	IReadOnlyList<string> FailureMessages);

/// <summary>
/// Deterministic fault injection points used by interruption and rollback tests.
/// </summary>
internal enum ApplyFaultInjectionPoint
{
	None = 0,
	AfterJournalCreated = 1,
	AfterStagingFilesWritten = 2,
	BeforeCommitSwap = 3,
	MidCommitAfterFirstFile = 4,
	AfterCommitBeforeJournalComplete = 5,
}
