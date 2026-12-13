namespace DeckSyncVault.Plugin.Backups;

/// <summary>
/// Thrown when an off-machine backup provider fails due to authentication, privacy policy, rate limiting,
/// transport timeout, or remote storage errors.
/// </summary>
public sealed class BackupStoreException : Exception
{
	public BackupStoreException(string providerId, string errorCode, string message)
		: base(message)
	{
		ProviderId = providerId;
		ErrorCode = errorCode;
	}

	public BackupStoreException(string providerId, string errorCode, string message, Exception innerException)
		: base(message, innerException)
	{
		ProviderId = providerId;
		ErrorCode = errorCode;
	}

	public string ProviderId { get; }

	public string ErrorCode { get; }
}
