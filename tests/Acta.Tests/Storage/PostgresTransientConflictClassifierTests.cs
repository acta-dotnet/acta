using Acta.Postgres;
using Npgsql;
using Xunit;

namespace Acta.Tests.Storage;

/// <summary>
/// <see cref="PostgresDialect.IsTransientConflict"/> answers true for the two aborts a whole replay cures, a deadlock
/// victim and a serialization failure, and false for any other failure, a cancellation included.
/// </summary>
public class PostgresTransientConflictClassifierTests
{
    private static readonly PostgresDialect Dialect = new();

    [Theory]
    [InlineData(PostgresErrorCodes.DeadlockDetected)]
    [InlineData(PostgresErrorCodes.SerializationFailure)]
    public void A_deadlock_victim_and_a_serialization_failure_are_transient(string sqlState) =>
        Assert.True(Dialect.IsTransientConflict(Server(sqlState)));

    [Fact]
    public void Another_sqlstate_is_not_transient() =>
        Assert.False(Dialect.IsTransientConflict(Server(PostgresErrorCodes.UniqueViolation)));

    [Fact]
    public void A_non_database_exception_is_not_transient() => Assert.False(Dialect.IsTransientConflict(new InvalidOperationException()));

    /// <summary>Npgsql reports a command its token cancelled as OperationCanceledException over the server's 57014.</summary>
    [Fact]
    public void A_cancellation_is_not_transient()
    {
        var cancelled = Server(PostgresErrorCodes.QueryCanceled);
        Assert.False(Dialect.IsTransientConflict(new OperationCanceledException("cancelled", cancelled)));
        Assert.False(Dialect.IsTransientConflict(cancelled));
    }

    private static PostgresException Server(string sqlState) => new("message", "ERROR", "ERROR", sqlState);
}
