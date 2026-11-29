using System.Data.Common;
using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Acta.Sqlite;

/// <summary>
/// Transactional external-outbox staging for SQLite producers. Validates an <see cref="EnqueueJobRequest"/>
/// through the shared staging core and executes one canonical <c>acta_outbox</c> INSERT on the caller's own
/// open <see cref="SqliteTransaction"/>, so the outbox row commits or rolls back with the producer's own
/// business writes. Zero configuration: no dependency injection, no <c>UseActa</c>, no ledger connection;
/// reference the package, write <c>using Acta.Sqlite;</c>, and call the extension. The database defaults populate
/// the operational columns; the worker-side relay drains the table.
/// </summary>
public static class SqliteOutboxStagingExtensions
{
    /// <summary>
    /// Stages <paramref name="request"/> as one outbox row on this transaction, committed or rolled back with it, and
    /// returns the bare ref of the job the relay enqueues for it: the row is in no ledger yet, so on a named ledger it
    /// equals that job's ref only by <c>Bare</c>. The request takes no parent. A
    /// <see cref="EnqueueJobRequest.IdempotencyKey"/> is optional and works as on a direct enqueue: when another job
    /// holds the key, the record is deduplicated onto that job and the returned ref names no job.
    /// <paramref name="table"/> is the table the relay's source reads.
    /// </summary>
    public static Task<JobRef> AddToActaOutboxAsync(
        this SqliteTransaction transaction,
        EnqueueJobRequest request,
        string table = "acta_outbox",
        CancellationToken cancellationToken = default
    ) => StageAsync(transaction, request, table, schema: null, cancellationToken);

    /// <summary>
    /// Adds this insert to the staging core, for a context configured with <c>UseActaOutbox</c>, whose schema names an
    /// attached database as the relay source's does.
    /// </summary>
    static SqliteOutboxStagingExtensions() =>
        OutboxStaging.AddInsert(typeof(SqliteConnection), (transaction, request, table, schema, ct) =>
            StageAsync((SqliteTransaction)transaction, request, table, schema, ct)
        );

    private static Task<JobRef> StageAsync(
        SqliteTransaction transaction,
        EnqueueJobRequest request,
        string table,
        string? schema,
        CancellationToken cancellationToken
    )
    {
        // Shared prologue: identifier qualification, request validation/projection, and the structural
        // transaction guard, all before any I/O and identical across every provider. Without a schema the table is named
        // in main, where the relay reads it, so a temporary table of the same name cannot take the row.
        var (row, connection, sql) = OutboxStaging.Prepare(transaction, request, table, schema ?? "main");
        return InsertAsync(transaction, connection, row, sql, cancellationToken);
    }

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
        // Explicit SqliteType (never AddWithValue, per the AOT parameter-metadata policy). The raw Guid binds
        // to TEXT with Microsoft.Data.Sqlite's canonical encoding; instants use the millisecond ISO text.
        p.Add(new SqliteParameter("@job_ref", SqliteType.Text) { Value = row.JobRef });
        p.Add(new SqliteParameter("@namespace_name", SqliteType.Text) { Value = row.JobNamespace });
        p.Add(new SqliteParameter("@job_name", SqliteType.Text) { Value = row.JobName });
        p.Add(new SqliteParameter("@input_format_id", SqliteType.Integer) { Value = (long)row.InputFormatId });
        p.Add(new SqliteParameter("@input", SqliteType.Blob) { Value = (object?)row.Input ?? DBNull.Value });
        p.Add(new SqliteParameter("@idempotency_key", SqliteType.Text) { Value = (object?)row.IdempotencyKey ?? DBNull.Value });
        p.Add(new SqliteParameter("@correlation_key", SqliteType.Text) { Value = (object?)row.CorrelationKey ?? DBNull.Value });
        p.Add(new SqliteParameter("@concurrency_key", SqliteType.Text) { Value = (object?)row.ConcurrencyKey ?? DBNull.Value });
        p.Add(new SqliteParameter("@lane_name", SqliteType.Text) { Value = (object?)row.Lane ?? DBNull.Value });
        p.Add(
            new SqliteParameter("@job_priority_code", SqliteType.Integer)
            {
                Value = row.PriorityCode is { } code ? (long)code : DBNull.Value,
            }
        );
        p.Add(
            new SqliteParameter("@next_run_at_utc", SqliteType.Text)
            {
                Value = row.NextRunAtUtc is { } next
                    ? next.ToString(SqliteOutboxDialect.InstantFormat, CultureInfo.InvariantCulture)
                    : DBNull.Value,
            }
        );
        p.Add(
            new SqliteParameter("@delay_seconds", SqliteType.Integer) { Value = row.DelaySeconds is { } delay ? (long)delay : DBNull.Value }
        );
        p.Add(new SqliteParameter("@tenant_name", SqliteType.Text) { Value = (object?)row.TenantName ?? DBNull.Value });
        p.Add(new SqliteParameter("@meta", SqliteType.Text) { Value = (object?)row.Meta ?? DBNull.Value });

        await command.ExecuteNonQueryAsync(cancellationToken);
        return new JobRef(row.JobRef);
    }
}
