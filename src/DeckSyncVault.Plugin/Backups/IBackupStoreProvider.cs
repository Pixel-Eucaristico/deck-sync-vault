using DeckSyncVault.Plugin.Snapshots;

namespace DeckSyncVault.Plugin.Backups;

/// <summary>
/// Target-agnostic port for off-machine encrypted snapshot storage shared across GitHub (E02) and Google Drive (E03).
/// Implementations must transport only pre-encrypted envelopes and never persist or log plain-text credentials (INV-4, INV-7).
/// </summary>
public interface IBackupStoreProvider
{
	/// <summary>
	/// Stable provider identifier (for example, <c>github</c> or <c>google-drive</c>).
	/// </summary>
	string ProviderId { get; }

	/// <summary>
	/// Verifies remote reachability, authentication, and privacy constraints (for example, private repository check).
	/// </summary>
	Task<BackupConnectionStatus> ValidateConnectionAsync(CancellationToken cancellationToken = default);

	/// <summary>
	/// Uploads a sealed, serialized <see cref="EncryptedSnapshotEnvelope"/> to the remote backup store.
	/// </summary>
	Task<BackupUploadResult> UploadSnapshotAsync(
		EncryptedSnapshotEnvelope envelope,
		ReadOnlyMemory<byte> serializedEnvelopeBytes,
		CancellationToken cancellationToken = default);

	/// <summary>
	/// Lists available encrypted snapshots in the remote store ordered newest-first by <see cref="BackupSnapshotDescriptor.CreatedUtc"/>.
	/// </summary>
	Task<IReadOnlyList<BackupSnapshotDescriptor>> ListSnapshotsAsync(CancellationToken cancellationToken = default);

	/// <summary>
	/// Downloads the raw serialized <see cref="EncryptedSnapshotEnvelope"/> bytes for the selected snapshot descriptor.
	/// </summary>
	Task<ReadOnlyMemory<byte>> DownloadSnapshotAsync(
		BackupSnapshotDescriptor descriptor,
		CancellationToken cancellationToken = default);
}
