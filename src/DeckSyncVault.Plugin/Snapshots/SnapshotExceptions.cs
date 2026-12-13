namespace DeckSyncVault.Plugin.Snapshots;

/// <summary>
/// Thrown when a canonical snapshot payload or encrypted envelope has an unsupported version,
/// malformed structure, unsafe path, or failed SHA-256 integrity check.
/// </summary>
public sealed class SnapshotFormatException : Exception
{
	public SnapshotFormatException(string message)
		: base(message)
	{
	}

	public SnapshotFormatException(string message, Exception innerException)
		: base(message, innerException)
	{
	}
}

/// <summary>
/// Thrown when an encrypted snapshot envelope fails authenticated decryption due to an incorrect
/// owner recovery key, tampered ciphertext, or modified header metadata (INV-7).
/// </summary>
public sealed class SnapshotDecryptionException : Exception
{
	public SnapshotDecryptionException(string message)
		: base(message)
	{
	}

	public SnapshotDecryptionException(string message, Exception innerException)
		: base(message, innerException)
	{
	}
}
