using System.Data.Common;
using System.Reflection;

namespace Acta;

/// <summary>
/// The external-outbox source session's <see cref="ISqlDialect"/>, over the source provider's ledger dialect. Unlike the
/// ledger, every provider drives its outbox claim and finalize commands through inline SQL, since Acta installs no routine
/// in a producer database; the claim's RETURNING or OUTPUT rows come from the last statement, and the two-statement claim
/// runs under one write transaction. The ledger-only binder surface (enqueue, definition, completion) is never reached
/// from the outbox store and throws. The ledger dialect supplies connection creation, parameter binding, and error
/// classification.
/// </summary>
internal class OutboxSourceDialect(ISqlDialect inner) : ISqlDialect
{
    public DbProvider Provider => inner.Provider;

    public string DialectToken => inner.DialectToken;

    public Assembly ProviderAssembly => inner.ProviderAssembly;

    public bool ResultSetIsLast => true;

    public ValueTask<bool> ReadPayloadRowAsync(DbDataReader reader, CancellationToken ct) => inner.ReadPayloadRowAsync(reader, ct);

    /// <summary>
    /// Recover-expired then claim run as two statements; one transaction gives the claim statement the
    /// recovered rows and keeps the lease stamp atomic. Servers own it inside the command; the SQLite
    /// ledger dialect begins an immediate transaction.
    /// </summary>
    public DbTransaction? BeginOwnedWriteTransaction(DbConnection connection) => inner.BeginOwnedWriteTransaction(connection);

    public DbTransaction? BeginInlineWriteTransaction(DbConnection connection, bool multiStatement) =>
        inner.BeginInlineWriteTransaction(connection, multiStatement);

    public bool SplitInlineStatements(DbConnection connection) => inner.SplitInlineStatements(connection);

    public SemaphoreSlim? OwnedWriteQueue(string connectionString) => inner.OwnedWriteQueue(connectionString);

    public bool IsTransientConflict(Exception exception) => inner.IsTransientConflict(exception);

    public bool IsCancellation(Exception exception) => inner.IsCancellation(exception);

    public DbConnection CreateConnection(string connectionString) => inner.CreateConnection(connectionString);

    /// <summary>
    /// Outbox source writes run inside <see cref="BeginInlineWriteTransaction"/> (READ COMMITTED on CockroachDB) and
    /// reads take no row locks, so a producer's CockroachDB business database may stay at SERIALIZABLE.
    /// </summary>
    public ValueTask VerifyOwnedConnectionAsync(DbConnection connection, CancellationToken ct) => ValueTask.CompletedTask;

    public bool OwnsConnection(DbConnection connection) => inner.OwnsConnection(connection);

    public void PrepareCallerConnection(DbConnection connection) => inner.PrepareCallerConnection(connection);

    public void PrepareInlineCommand(DbCommand command) => inner.PrepareInlineCommand(command);

    public virtual DbParameter CreateParameter(DbParameterSpec spec) => inner.CreateParameter(spec);

    /// <summary>
    /// The outbox source never invokes a routine or a ledger bulk binder; the store composes inline SQL
    /// and binds scalar parameters only. These stay unreachable rather than shipping a second binder path.
    /// </summary>
    private static NotSupportedException NotOutbox([System.Runtime.CompilerServices.CallerMemberName] string member = "") =>
        new($"The external-outbox source dialect runs inline SQL only; '{member}' is not part of its surface.");

    public void ConfigureRoutineCommand(DbCommand command, string schema, string routineName) => throw NotOutbox();

    public void BindExcludedDefinitionIds(DbCommand command, int[]? definitionIds) => throw NotOutbox();

    public void BindHeldLeases(
        DbCommand command,
        IReadOnlyList<(long JobId, long ExecutionNumber)> executions,
        IReadOnlyList<LockToken> locks
    ) => throw NotOutbox();

    public void BindEnqueueJob(DbCommand command, JobEnqueueValues row, Guid jobRef, string schema) => throw NotOutbox();

    public void BindEnqueueJobs(DbCommand command, IReadOnlyList<JobEnqueueValues> rows, IReadOnlyList<Guid> jobRefs, string schema) =>
        throw NotOutbox();

    public void BindRegisterDefinitions(DbCommand command, int namespaceId, IReadOnlyList<DefinitionValues> rows, string schema) =>
        throw NotOutbox();

    public void BindRegisterSchedules(
        DbCommand command,
        IReadOnlyList<DefinitionSchedules> definitions,
        IReadOnlyList<Guid> slotRefs,
        string schema
    ) => throw NotOutbox();

    public void BindCompleteExecutions(DbCommand command, CompleteExecutionsCommand request, string schema) => throw NotOutbox();

    public void BindAdmitScheduleFirings(DbCommand command, AdmitScheduleFiringsCommand request) => throw NotOutbox();

    public void BindPublishCalendar(DbCommand command, IReadOnlyList<PublishCalendarValues> rows) => throw NotOutbox();
}
