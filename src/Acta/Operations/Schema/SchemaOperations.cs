using System.Data.Common;

namespace Acta;

/// <summary>
/// The schema bootstrap's statements, each run over the caller's connection: the installer lock, the migration-history
/// table and its rows, the drop, and the probe of a producer's outbox table.
/// </summary>
internal sealed class SchemaOperations(DbConnection connection, SqlResourceCatalog sql, int commandTimeoutSeconds)
{
    private readonly AcquireSchemaLockHandler _acquireSchemaLock = new(connection, sql, commandTimeoutSeconds);
    private readonly EnsureMigrationsHandler _ensureMigrations = new(connection, sql, commandTimeoutSeconds);
    private readonly ListAppliedMigrationsHandler _listAppliedMigrations = new(connection, sql, commandTimeoutSeconds);
    private readonly DropSchemaHandler _dropSchema = new(connection, sql, commandTimeoutSeconds);
    private readonly GetOutboxTableHandler _getOutboxTable = new(connection, sql, commandTimeoutSeconds);

    /// <summary>
    /// Takes the per-schema installer lock inside the migration transaction and holds it until that transaction ends, so two
    /// installers never interleave.
    /// </summary>
    public Task AcquireSchemaLockAsync(DbTransaction transaction, string schemaName, CancellationToken ct) =>
        _acquireSchemaLock.HandleAsync(new AcquireSchemaLockCommand(transaction, AcquireSchemaLockHandler.LockKey(schemaName)), ct);

    /// <summary>The same lock under the database's outbox key, inside the outbox install transaction.</summary>
    public Task AcquireOutboxLockAsync(DbTransaction transaction, CancellationToken ct) =>
        _acquireSchemaLock.HandleAsync(new AcquireSchemaLockCommand(transaction, AcquireSchemaLockHandler.OutboxLockKey), ct);

    /// <summary>
    /// Whether the catalog's outbox table exists and holds every required outbox index, read in
    /// <paramref name="transaction"/> when one is given.
    /// </summary>
    public Task<GetOutboxTableResponse> GetOutboxTableAsync(DbTransaction? transaction, CancellationToken ct) =>
        _getOutboxTable.HandleAsync(new GetOutboxTableQuery(transaction), ct);

    /// <summary>
    /// Creates the migration-history table when it is missing, inside the migration transaction. An existing table keeps
    /// every row it has.
    /// </summary>
    public Task EnsureMigrationsAsync(DbTransaction transaction, CancellationToken ct) =>
        _ensureMigrations.HandleAsync(new EnsureMigrationsCommand(transaction), ct);

    /// <summary>Reads the migration history, inside <paramref name="transaction"/> when one is given.</summary>
    public Task<ListAppliedMigrationsResponse> ListAppliedMigrationsAsync(DbTransaction? transaction, CancellationToken ct) =>
        _listAppliedMigrations.HandleAsync(new ListAppliedMigrationsQuery(transaction), ct);

    /// <summary>
    /// Drops everything Acta installed in the schema, the history table included, outside any transaction. A schema that is
    /// already gone drops nothing and succeeds.
    /// </summary>
    public Task DropSchemaAsync(CancellationToken ct) => _dropSchema.HandleAsync(ct);
}
