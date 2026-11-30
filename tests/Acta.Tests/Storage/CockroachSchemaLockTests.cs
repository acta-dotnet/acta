using Acta.Postgres;
using Npgsql;
using Xunit;

namespace Acta.Tests.Storage;

/// <summary>
/// Pins <see cref="CockroachSchemaLock.IsSchemaLockedConflict"/> against CockroachDB's real <c>57000</c> error shape
/// (where <c>schema_locked</c> lives in <c>Detail</c> and <c>is locked</c> in <c>MessageText</c>) so generic
/// operator-intervention errors are never retried.
/// </summary>
public sealed class CockroachSchemaLockTests
{
    [Fact]
    public void Cockroach_57000_with_schema_locked_in_detail_is_classified_retryable()
    {
        var ex = new PostgresException(
            messageText: "this schema change is disallowed because table \"alerts\" is locked and this operation cannot automatically unlock the table",
            severity: "ERROR",
            invariantSeverity: "ERROR",
            sqlState: PostgresErrorCodes.OperatorIntervention,
            detail: "To unlock the table, execute `ALTER TABLE alerts SET (schema_locked = false);`"
        );

        Assert.True(CockroachSchemaLock.IsSchemaLockedConflict(ex));
    }

    [Fact]
    public void Cockroach_57000_with_redacted_detail_is_classified_retryable()
    {
        // Npgsql omits Detail by default unless Include Error Detail=true; MessageText alone must still match.
        var ex = new PostgresException(
            messageText: "this schema change is disallowed because table \"alerts\" is locked and this operation cannot automatically unlock the table",
            severity: "ERROR",
            invariantSeverity: "ERROR",
            sqlState: PostgresErrorCodes.OperatorIntervention,
            detail: null
        );

        Assert.True(CockroachSchemaLock.IsSchemaLockedConflict(ex));
    }

    [Fact]
    public void Generic_57000_without_schema_locked_context_is_not_classified_retryable()
    {
        var ex = new PostgresException(
            messageText: "canceling statement due to administrator command",
            severity: "ERROR",
            invariantSeverity: "ERROR",
            sqlState: PostgresErrorCodes.OperatorIntervention
        );

        Assert.False(CockroachSchemaLock.IsSchemaLockedConflict(ex));
    }

    [Fact]
    public void Non_57000_sqlstate_is_not_classified_as_schema_locked()
    {
        var ex = new PostgresException(
            messageText: "table is locked",
            severity: "ERROR",
            invariantSeverity: "ERROR",
            sqlState: PostgresErrorCodes.LockNotAvailable,
            detail: "schema_locked = false"
        );

        Assert.False(CockroachSchemaLock.IsSchemaLockedConflict(ex));
    }
}
