namespace DeckSyncVault.Plugin.HostStorage;

/// <summary>
/// Thrown when the expected Macro Deck host data directory or required layout folder does not exist.
/// </summary>
public sealed class HostDataNotFoundException : Exception
{
	public HostDataNotFoundException(string message)
		: base(message)
	{
	}

	public HostDataNotFoundException(string message, Exception innerException)
		: base(message, innerException)
	{
	}
}

/// <summary>
/// Thrown when the Macro Deck host database schema or profile JSON layout is unrecognized (INV-5).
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
/// Thrown when post-write verification detects an excluded path or sensitive secret in a snapshot or log (INV-4).
/// </summary>
public sealed class SnapshotLeakDetectedException : Exception
{
	public SnapshotLeakDetectedException(string message)
		: base(message)
	{
	}
}

/// <summary>
/// Thrown when a staged update targets an excluded, non-syncable, or unsafe host path (INV-4).
/// </summary>
public sealed class UnsafeHostPathException : Exception
{
	public UnsafeHostPathException(string message)
		: base(message)
	{
	}
}

/// <summary>
/// Thrown when an atomic deck update fails during staging or commit, reporting whether automatic rollback
/// from the pre-change snapshot succeeded (INV-3).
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
