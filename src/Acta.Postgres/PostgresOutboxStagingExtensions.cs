using System.Data.Common;
using Npgsql;
using NpgsqlTypes;

namespace Acta.Postgres;

/// <summary>
/// Transactional external-outbox staging for PostgreSQL producers: validates an <see cref="EnqueueJobRequest"/>
/// through the shared staging core and executes one canonical <c>acta_outbox</c> INSERT on the caller's own open
/// <see cref="NpgsqlTransaction"/>, so the outbox row commits or rolls back with the producer's business writes. Zero
/// configuration: no dependency injection, no <c>UseActa</c>, no ledger connection; reference the package, write
/// <c>using Acta.Postgres;</c>, and call the extension. The database defaults populate the operational columns
/// (<c>created_at_utc</c>, <c>outbox_status_code</c>, <c>failure_count</c>, <c>next_attempt_at_utc</c>); the relay drains the table.
/// </summary>
public static class PostgresOutboxStagingExtensions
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
        this NpgsqlTransaction transaction,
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
    static PostgresOutboxStagingExtensions() =>
        OutboxStaging.AddInsert(typeof(NpgsqlConnection), (transaction, request, table, schema, ct) =>
            ((NpgsqlTransaction)transaction).AddToActaOutboxAsync(request, table, schema, ct)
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

        var p = command.Parameters;
        p.Add(new NpgsqlParameter("@job_ref", NpgsqlDbType.Uuid) { Value = row.JobRef });
        p.Add(new NpgsqlParameter("@namespace_name", NpgsqlDbType.Varchar) { Value = row.JobNamespace });
        p.Add(new NpgsqlParameter("@job_name", NpgsqlDbType.Varchar) { Value = row.JobName });
        p.Add(new NpgsqlParameter("@input_format_id", NpgsqlDbType.Smallint) { Value = (short)row.InputFormatId });
        p.Add(new NpgsqlParameter("@input", NpgsqlDbType.Bytea) { Value = (object?)row.Input ?? DBNull.Value });
        p.Add(new NpgsqlParameter("@idempotency_key", NpgsqlDbType.Varchar) { Value = (object?)row.IdempotencyKey ?? DBNull.Value });
        p.Add(new NpgsqlParameter("@correlation_key", NpgsqlDbType.Varchar) { Value = (object?)row.CorrelationKey ?? DBNull.Value });
        p.Add(new NpgsqlParameter("@concurrency_key", NpgsqlDbType.Varchar) { Value = (object?)row.ConcurrencyKey ?? DBNull.Value });
        p.Add(new NpgsqlParameter("@lane_name", NpgsqlDbType.Varchar) { Value = (object?)row.Lane ?? DBNull.Value });
        p.Add(
            new NpgsqlParameter("@job_priority_code", NpgsqlDbType.Smallint)
            {
                Value = row.PriorityCode is { } code ? (short)code : DBNull.Value,
            }
        );
        p.Add(new NpgsqlParameter("@next_run_at_utc", NpgsqlDbType.TimestampTz) { Value = (object?)row.NextRunAtUtc ?? DBNull.Value });
        p.Add(new NpgsqlParameter("@delay_seconds", NpgsqlDbType.Integer) { Value = (object?)row.DelaySeconds ?? DBNull.Value });
        p.Add(new NpgsqlParameter("@tenant_name", NpgsqlDbType.Varchar) { Value = (object?)row.TenantName ?? DBNull.Value });
        p.Add(new NpgsqlParameter("@meta", NpgsqlDbType.Jsonb) { Value = (object?)row.Meta ?? DBNull.Value });

        await command.ExecuteNonQueryAsync(cancellationToken);
        return new JobRef(row.JobRef);
    }
}
