namespace DeckSyncVault.Plugin.Backups;

/// <summary>
/// Provider-agnostic summary of a stored off-machine encrypted snapshot (E02 GitHub, E03 Google Drive).
/// </summary>
public sealed record BackupSnapshotDescriptor(
	string SnapshotId,
	string ProviderId,
	string RemoteLocator,
	DateTimeOffset CreatedUtc,
	string OriginHostId,
	string HostSchemaVersion,
	int ItemCount,
	long TotalUncompressedBytes,
	long EncryptedByteLength,
	string PayloadSha256);

/// <summary>
/// Result of verifying connectivity and privacy requirements for an off-machine backup provider.
/// </summary>
public sealed record BackupConnectionStatus(
	bool IsReachable,
	bool IsPrivate,
	string ProviderId,
	string Summary,
	string? ErrorCode = null);

/// <summary>
/// Outcome of uploading an encrypted snapshot envelope to an off-machine backup store.
/// </summary>
public sealed record BackupUploadResult(
	BackupSnapshotDescriptor Descriptor,
	DateTimeOffset UploadedAtUtc,
	string? RemoteRevision = null);
