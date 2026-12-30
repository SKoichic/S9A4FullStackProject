using System;

namespace FreshRoot;

internal class MySqlStorageException : Exception
{
	public MySqlStorageException(string message) : base(message) { }
	public MySqlStorageException(string message, Exception innerException) : base(message, innerException) { }
}

internal sealed class MySqlUnsupportedServerException : MySqlStorageException
{
	public MySqlUnsupportedServerException(string actualVersion)
		: base("MySQL 8.4 is required; the server reported version '" + actualVersion + "'.") { }
}

internal sealed class MySqlMigrationException : MySqlStorageException
{
	public string Code { get; }

	public MySqlMigrationException(string code, string message, Exception innerException = null)
		: base(code + ": " + message, innerException)
	{
		Code = code;
	}
}

internal sealed class MySqlSchemaValidationException : MySqlStorageException
{
	public string Code { get; }

	public MySqlSchemaValidationException(string code, string message)
		: base(code + ": " + message)
	{
		Code = code;
	}
}

internal sealed class MySqlLeaseHeldException : MySqlStorageException
{
	public MySqlLeaseHeldException(string scopeKey)
		: base("A live writer lease already exists for scope '" + scopeKey + "'.") { }
}

internal sealed class MySqlStaleWriterLeaseException : MySqlStorageException
{
	public MySqlStaleWriterLeaseException(string scopeKey)
		: base("Writer lease is no longer valid for scope '" + scopeKey + "'.") { }
}

internal sealed class MySqlLeaseLostException : MySqlStorageException
{
	public MySqlLeaseLostException(string scopeKey)
		: base("Writer lease was lost or expired for scope '" + scopeKey + "'.") { }
}

internal sealed class MySqlIdempotencyConflictException : MySqlStorageException
{
	public MySqlIdempotencyConflictException(string operationKey)
		: base("Operation '" + operationKey + "' was already recorded with a different request fingerprint.") { }
}

internal sealed class MySqlIdempotencyConcurrencyException : MySqlStorageException
{
	public MySqlIdempotencyConcurrencyException(string operationKey)
		: base("Operation '" + operationKey + "' is still being recorded by another transaction.") { }
}

internal sealed class MySqlSequenceExhaustedException : MySqlStorageException
{
	public MySqlSequenceExhaustedException(string scopeKey, string sequenceName)
		: base("Sequence '" + scopeKey + "/" + sequenceName + "' does not have enough values left.") { }
}

internal class MySqlDomainException : MySqlStorageException
{
	public string Code { get; }

	public MySqlDomainException(string code, string message, Exception innerException = null)
		: base(code + ": " + message, innerException)
	{
		Code = code;
	}
}

internal sealed class MySqlIdentityException : MySqlDomainException
{
	public MySqlIdentityException(string code, string message, Exception innerException = null)
		: base(code, message, innerException) { }
}

internal enum MySqlCommitFailureKind
{
	DefiniteRollback,
	UnknownOutcome
}

internal sealed class MySqlCommitException : MySqlStorageException
{
	public MySqlCommitFailureKind Kind { get; }

	public MySqlCommitException(MySqlCommitFailureKind kind, Exception innerException)
		: base(kind == MySqlCommitFailureKind.DefiniteRollback
			? "MySQL rolled back the transaction; it was not committed."
			: "MySQL commit outcome is unknown; do not assume rollback.", innerException)
	{
		Kind = kind;
	}
}
