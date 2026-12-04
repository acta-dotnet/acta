using System.Data.Common;

namespace Acta;

/// <summary>
/// <see cref="SchemaOperations.AcquireSchemaLockAsync"/>, <see cref="SchemaOperations.AcquireOutboxLockAsync"/>, and the
/// ledger lock <see cref="RegisterLedgerHandler"/> takes. SQLite names no lock: its immediate install or deploy
/// transaction already holds the one write lock.
/// </summary>
internal sealed class AcquireSchemaLockHandler(DbConnection connection, SqlResourceCatalog sql, int commandTimeoutSeconds)
{
    /// <summary>
    /// The key every outbox install locks: one per database, not per table, since an unqualified name and a qualified one
    /// can name the same table.
    /// </summary>
    public const string OutboxLockKey = "acta-outbox";

    /// <summary>
    /// The key every installer locks before it reads migration history: the bootstrap here, and the published provisioning
    /// scripts, which take the same key. The schema is its only word, so a SQL Server script relocated by replacing the
    /// schema name throughout keeps naming the key its bootstrap takes. PostgreSQL's script takes the key's
    /// <see cref="AdvisoryLockKey"/> number, which no such replacement moves.
    /// </summary>
    public static string LockKey(string schemaName) => $"{schemaName}-migrations";

    /// <summary>The key a deploy locks before it adds a schema's ledger row or names it, so of two at once one does.</summary>
    public static string LedgerLockKey(string schemaName) => $"{schemaName}-ledger";

    public async Task HandleAsync(AcquireSchemaLockCommand command, CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = command.Transaction;
        cmd.CommandTimeout = commandTimeoutSeconds;
        cmd.CommandText = sql.Load("AcquireSchemaLock");
        var key = cmd.CreateParameter();
        key.ParameterName = "@p_key";
        key.Value = sql.DialectToken == "pg" ? AdvisoryLockKey.Of(command.Key) : command.Key;
        cmd.Parameters.Add(key);
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
