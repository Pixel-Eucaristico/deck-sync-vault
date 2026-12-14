namespace DeckSyncVault.Plugin.HostStorage;

/// <summary>
/// Thrown when Macro Deck's official local loopback API (<c>macrodeck-mcp/1</c>) has not been configured yet.
/// </summary>
public sealed class HostApiNotConfiguredException : Exception
{
	public HostApiNotConfiguredException(string message)
		: base(message)
	{
	}
}

/// <summary>
/// Thrown when Macro Deck's official local loopback API (<c>macrodeck-mcp/1</c>) is unreachable or rejected authentication.
/// </summary>
public sealed class HostApiUnavailableException : Exception
{
	public HostApiUnavailableException(string message)
		: base(message)
	{
	}

	public HostApiUnavailableException(string message, Exception innerException)
		: base(message, innerException)
	{
	}
}

/// <summary>
/// Thrown when the Macro Deck local API reports an unsupported contract version (INV-5).
/// </summary>
public sealed class HostVersionMismatchException : Exception
{
	public HostVersionMismatchException(string message)
		: base(message)
	{
	}

	public HostVersionMismatchException(string message, Exception innerException)
		: base(message, innerException)
	{
	}
}

/// <summary>
/// Thrown when post-capture or post-write verification detects an excluded path or sensitive secret (INV-4).
/// </summary>
public sealed class SnapshotLeakDetectedException : Exception
{
	public SnapshotLeakDetectedException(string message)
		: base(message)
	{
	}
}

/// <summary>
/// Thrown when a snapshot item targets an excluded, non-syncable, or unsafe logical path (INV-4).
/// </summary>
public sealed class UnsafeHostPathException : Exception
{
	public UnsafeHostPathException(string message)
		: base(message)
	{
	}
}

/// <summary>
/// Thrown when applying a deck update through the official local API fails (INV-3).
/// </summary>
public sealed class DeckApplyFailedException : Exception
{
	public DeckApplyFailedException(
		string message,
		string applyId,
		string snapshotId,
		bool rollbackSucceeded,
		Exception innerException,
		Exception? rollbackException = null)
		: base(message, innerException)
	{
		ApplyId = applyId;
		SnapshotId = snapshotId;
		RollbackSucceeded = rollbackSucceeded;
		RollbackException = rollbackException;
	}

	public string ApplyId { get; }

	public string SnapshotId { get; }

	public bool RollbackSucceeded { get; }

	public Exception? RollbackException { get; }
}
