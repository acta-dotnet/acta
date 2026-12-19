using System.Data.Common;
using System.Reflection;

namespace Acta;

/// <summary>
/// Single provider seam: connection creation, parameter binding, routine invocation, and
/// bulk-shape binding for the SQL store. One implementation per <see cref="DbProvider"/>.
/// </summary>
internal interface ISqlDialect
{
    DbProvider Provider { get; }

    /// <summary>Filename dialect token for SQL resource resolution (e.g. <c>mssql</c>, <c>pg</c>).</summary>
    string DialectToken { get; }

    /// <summary>The assembly that embeds this dialect's SQL: the dialect's own, unless it wraps another's.</summary>
    Assembly ProviderAssembly => GetType().Assembly;

    /// <summary>
    /// Whether an inline command's result rows come from the LAST result set. SQLite and external
    /// outbox commands use this convention; server ledger commands expose one business result set.
    /// </summary>
    bool ResultSetIsLast => false;

    /// <summary>
    /// Advances a reader to a row that carries a stored payload, which may be large. Asynchronous by default. SQL Server
    /// reads such a row synchronously, because its driver's asynchronous row read slows down faster than the value grows.
    /// </summary>
    ValueTask<bool> ReadPayloadRowAsync(DbDataReader reader, CancellationToken ct) => new(reader.ReadAsync(ct));

    /// <summary>
    /// Begins a session-owned write transaction when the provider requires one. Server commands
    /// establish atomicity in the database and return null. SQLite uses BEGIN IMMEDIATE.
    /// </summary>
    DbTransaction? BeginOwnedWriteTransaction(DbConnection connection) => null;

    /// <summary>
    /// Begins a transaction block around an owned statement batch, where no owned write transaction holds it, when the
    /// server requires an explicit block to preserve transaction-local state or run split statements atomically.
    /// </summary>
    DbTransaction? BeginInlineWriteTransaction(DbConnection connection, bool multiStatement) => null;

    /// <summary>
    /// Whether an inline multi-statement write runs one statement per round trip inside its transaction block, so
    /// YugabyteDB can apply transparent query-layer retries to every statement rather than only the first.
    /// </summary>
    bool SplitInlineStatements(DbConnection connection) => false;

    /// <summary>
    /// The queue every session on this database shares for its owned write transactions, which then run one at a time in
    /// the order they ask; null when the database needs none, as server databases, which lock rows, do not.
    /// </summary>
    SemaphoreSlim? OwnedWriteQueue(string connectionString) => null;

    /// <summary>
    /// Acquires a persistent writer slot for a single-writer provider that reuses one open writer connection and
    /// prepared-command cache under <see cref="OwnedWriteQueue"/>; null for pooled multi-writer server providers.
    /// </summary>
    IOwnedWriteSession? AcquireOwnedWriteSession(string connectionString) => null;

    /// <summary>
    /// Whether the database aborted this command over a transient conflict with another transaction, such as a
    /// deadlock, that re-running the rolled-back command can recover from. The default treats nothing as transient;
    /// each provider names its own codes.
    /// </summary>
    bool IsTransientConflict(Exception exception) => false;

    /// <summary>
    /// Whether an exception is the provider's way of reporting that the command was aborted by the
    /// caller's own cancellation (SqlClient throws <c>SqlException</c> rather than
    /// <c>OperationCanceledException</c>). Consulted only when the token is already cancelled; the
    /// default treats nothing as cancellation-shaped. Providers whose ADO.NET client honors the
    /// token with a real <c>OperationCanceledException</c> need no override.
    /// </summary>
    bool IsCancellation(Exception exception) => false;

    /// <summary>
    /// The connection string a process that only reads the ledger opens, as the CLI's read verbs do. The default is the
    /// string as given; SQLite opens a file database read-only, so a read of a file that is not there never creates it.
    /// </summary>
    string ReadOnlyConnectionString(string connectionString) => connectionString;

    /// <summary>
    /// Whether an exception from a read-only session says the database holds no Acta schema. The default recognizes
    /// none; SQLite recognizes a database file that is not there and a table that is not in it.
    /// </summary>
    bool IsSchemaMissing(Exception exception) => false;

    DbConnection CreateConnection(string connectionString);

    /// <summary>
    /// A connection for statements the application writes itself, as the body of a database step does: the provider's
    /// own, without what <see cref="CreateConnection"/> adds for Acta's commands alone. The default has nothing to leave out.
    /// </summary>
    DbConnection CreateCallerConnection(string connectionString) => CreateConnection(connectionString);

    /// <summary>
    /// Verifies non-negotiable server invariants once on the session's first opened connection. The default is a no-op;
    /// PostgreSQL checks that CockroachDB runs at READ COMMITTED, where execution fences and lanes hold.
    /// </summary>
    ValueTask VerifyOwnedConnectionAsync(DbConnection connection, CancellationToken ct) => ValueTask.CompletedTask;

    /// <summary>
    /// Whether <paramref name="connection"/> is this provider's concrete ADO.NET connection type. Used
    /// to reject a caller-owned transaction from a different provider before any command executes. This
    /// is a structural check, not a database-identity probe.
    /// </summary>
    bool OwnsConnection(DbConnection connection);

    /// <summary>
    /// Prepares a caller-owned connection for a transactional enqueue: installs any connection-local SQL
    /// functions the provider's enqueue body requires and verifies its non-negotiable invariants. Routine
    /// providers need nothing (their routines join the caller's transaction as-is), so the default is a
    /// no-op. SQLite installs its blob/error functions and verifies <c>foreign_keys</c> is enabled without
    /// altering the caller's busy timeout, synchronous mode, or transaction kind.
    /// </summary>
    void PrepareCallerConnection(DbConnection connection) { }

    /// <summary>
    /// Adjusts an inline command's text once its parameters are bound, just before it executes. The default is a no-op;
    /// SQLite folds its <c>(@p IS NULL OR x)</c> catch-all filters against the bound values.
    /// </summary>
    void PrepareInlineCommand(DbCommand command) { }

    DbParameter CreateParameter(DbParameterSpec spec);

    void ConfigureRoutineCommand(DbCommand command, string schema, string routineName);

    /// <summary>
    /// Binds the batch claim's excluded-definition set in the provider-native shape (typed array or
    /// JSON array text). The parameter is always bound, because every dialect's claim text names it;
    /// a null or empty set binds the provider's "no filter" value.
    /// </summary>
    void BindExcludedDefinitionIds(DbCommand command, int[]? definitionIds);

    /// <summary>
    /// Binds the executions and lock holds a lease renewal holds in the provider-native shape (typed arrays or JSON array
    /// text).
    /// </summary>
    void BindHeldLeases(DbCommand command, IReadOnlyList<(long JobId, long ExecutionNumber)> executions, IReadOnlyList<LockToken> locks);

    /// <summary>Binds a one-row enqueue in the provider-native shape (typed arrays / TVP / JSON).</summary>
    void BindEnqueueJob(DbCommand command, JobEnqueueValues row, Guid jobRef, string schema);

    /// <summary>Binds a whole-batch enqueue in the provider-native shape; jobRefs align with rows.</summary>
    void BindEnqueueJobs(DbCommand command, IReadOnlyList<JobEnqueueValues> rows, IReadOnlyList<Guid> jobRefs, string schema);

    /// <summary>Binds the whole-namespace definition registration batch in the provider-native shape.</summary>
    void BindRegisterDefinitions(DbCommand command, int namespaceId, IReadOnlyList<DefinitionValues> rows, string schema);

    /// <summary>Binds the scheduled-job slot + schedule registration batches in the provider-native shape.</summary>
    void BindRegisterSchedules(
        DbCommand command,
        IReadOnlyList<DefinitionSchedules> definitions,
        IReadOnlyList<Guid> slotRefs,
        string schema
    );

    /// <summary>Binds an admission plan as the provider-native JSON text the apply reads.</summary>
    void BindAdmitScheduleFirings(DbCommand command, AdmitScheduleFiringsCommand request);

    /// <summary>Binds the schedules a calendar publication retimes as the provider-native JSON text the apply reads.</summary>
    void BindPublishCalendar(DbCommand command, IReadOnlyList<PublishCalendarValues> rows);

    /// <summary>Binds a batch completion's rows in the provider-native shape (typed arrays, a table type, or JSON array text).</summary>
    void BindCompleteExecutions(DbCommand command, CompleteExecutionsCommand request, string schema);
}
