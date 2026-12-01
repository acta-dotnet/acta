using System.Data;
using System.Data.Common;
using Microsoft.Data.SqlClient;

namespace Acta.SqlServer;

/// <summary>
/// Transactional external-outbox staging for SQL Server producers. Validates an <see cref="EnqueueJobRequest"/>
/// through the shared staging core and executes one canonical <c>acta_outbox</c> INSERT on the caller's own
/// open <see cref="SqlTransaction"/>, so the outbox row commits or rolls back with the producer's own
/// business writes. Zero configuration: no dependency injection, no <c>UseActa</c>, no ledger connection;
/// reference the package, write <c>using Acta.SqlServer;</c>, and call the extension. The database defaults populate
/// the operational columns; the worker-side relay drains the table.
/// </summary>
public static class SqlServerOutboxStagingExtensions
{
    /// <summary>
    /// Stages <paramref name="request"/> as one outbox row on this transaction, committed or rolled back with it, and
    /// returns the bare ref of the job the relay enqueues for it: the row is in no ledger yet, so on a named ledger it
    /// equals that job's ref only by <c>Bare</c>. The request takes no parent. A
    /// <see cref="EnqueueJobRequest.IdempotencyKey"/> is optional and works as on a direct enqueue: when another job
    /// holds the key, the record is deduplicated onto that job and the returned ref names no job.
    /// <paramref name="table"/> and <paramref name="schema"/> are the ones the relay's source reads.
    /// </summary>
    public static Task<JobRef> AddToActaOutboxAsync(
        this SqlTransaction transaction,
        EnqueueJobRequest request,
        string table = "acta_outbox",
        string? schema = null,
        CancellationToken cancellationToken = default
    )
    {
        // Shared prologue: identifier qualification, request validation/projection, and the structural
        // transaction guard, all before any I/O and identical across every provider.
        var (row, connection, sql) = OutboxStaging.Prepare(transaction, request, table, schema);
        return InsertAsync(transaction, connection, row, sql, cancellationToken);
    }

    /// <summary>Adds this insert to the staging core, for a context configured with <c>UseActaOutbox</c>.</summary>
    static SqlServerOutboxStagingExtensions() =>
        OutboxStaging.AddInsert(typeof(SqlConnection), (transaction, request, table, schema, ct) =>
            ((SqlTransaction)transaction).AddToActaOutboxAsync(request, table, schema, ct)
        );

    private static async Task<JobRef> InsertAsync(
        DbTransaction transaction,
        DbConnection connection,
        OutboxStagingValues row,
        string sql,
        CancellationToken cancellationToken
    )
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        AddParameters(command.Parameters, row);
        await command.ExecuteNonQueryAsync(cancellationToken);
        return new JobRef(row.JobRef);
    }

    /// <summary>The insert's parameters, each declared as the outbox column it writes.</summary>
    internal static void AddParameters(DbParameterCollection p, OutboxStagingValues row)
    {
        p.Add(new SqlParameter("@job_ref", SqlDbType.UniqueIdentifier) { Value = row.JobRef });
        p.Add(new SqlParameter("@namespace_name", SqlDbType.VarChar, 128) { Value = row.JobNamespace });
        p.Add(new SqlParameter("@job_name", SqlDbType.VarChar, 128) { Value = row.JobName });
        p.Add(new SqlParameter("@input_format_id", SqlDbType.TinyInt) { Value = row.InputFormatId });
        p.Add(new SqlParameter("@input", SqlDbType.VarBinary, -1) { Value = (object?)row.Input ?? DBNull.Value });
        p.Add(new SqlParameter("@idempotency_key", SqlDbType.VarChar, 128) { Value = (object?)row.IdempotencyKey ?? DBNull.Value });
        p.Add(new SqlParameter("@correlation_key", SqlDbType.VarChar, 64) { Value = (object?)row.CorrelationKey ?? DBNull.Value });
        p.Add(new SqlParameter("@concurrency_key", SqlDbType.VarChar, 128) { Value = (object?)row.ConcurrencyKey ?? DBNull.Value });
        p.Add(new SqlParameter("@lane_name", SqlDbType.VarChar, 128) { Value = (object?)row.Lane ?? DBNull.Value });
        p.Add(new SqlParameter("@job_priority_code", SqlDbType.TinyInt) { Value = row.PriorityCode is { } code ? code : DBNull.Value });
        p.Add(new SqlParameter("@next_run_at_utc", SqlDbType.DateTime2) { Value = (object?)row.NextRunAtUtc ?? DBNull.Value });
        p.Add(new SqlParameter("@delay_seconds", SqlDbType.Int) { Value = (object?)row.DelaySeconds ?? DBNull.Value });
        p.Add(new SqlParameter("@tenant_name", SqlDbType.VarChar, 128) { Value = (object?)row.TenantName ?? DBNull.Value });
        p.Add(new SqlParameter("@meta", SqlDbType.NVarChar, -1) { Value = (object?)row.Meta ?? DBNull.Value });
    }
}
