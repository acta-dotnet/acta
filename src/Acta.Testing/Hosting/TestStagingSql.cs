using System.Data.Common;
using System.Globalization;

namespace Acta.Testing;

/// <summary>
/// Parameterized SQL helpers for <see cref="ActaTestHost"/> and <see cref="WaitTimeoutStaging"/>.
/// Runs direct schema-qualified statements over <see cref="IDbSession"/> and <see cref="ISqlDialect"/>
/// so <c>Acta.Testing</c> requires neither entity classes nor expression-tree query builders.
/// </summary>
internal static class TestStagingSql
{
    internal readonly struct PendingCheckpoint(CheckpointKind kind, string checkpointName, DateTime? dueAtUtc)
    {
        public readonly CheckpointKind Kind = kind;
        public readonly string CheckpointName = checkpointName;
        public readonly DateTime? DueAtUtc = dueAtUtc;
    }

    public static Task<int> CountDueReadyJobsAsync(IDbSession db, int namespaceId, DateTime now, CancellationToken ct) =>
        QueryScalarInt32Async(
            db,
            "SELECT COUNT(*) FROM {{schema}}.jobs_state WHERE namespace_id = @p_namespace_id AND job_status_code = @p_job_status_code AND (next_run_at_utc IS NULL OR next_run_at_utc <= @p_next_run_at_utc)",
            (cmd, dialect) =>
            {
                cmd.Add(dialect, ActaSchema.JobState.NamespaceId, namespaceId);
                cmd.Add(dialect, ActaSchema.JobState.JobStatusCode, JobStatus.Ready);
                cmd.Add(dialect, ActaSchema.JobState.NextRunAtUtc, now);
            },
            ct
        );

    public static Task<int> SetJobNextRunAsync(IDbSession db, long jobId, DateTime nextRunAtUtc, CancellationToken ct) =>
        ExecuteWriteAsync(
            db,
            "UPDATE {{schema}}.jobs_state SET next_run_at_utc = @p_next_run_at_utc, modified_at_utc = {{utc_now}} WHERE job_id = @p_job_id",
            (cmd, dialect) =>
            {
                cmd.Add(dialect, ActaSchema.JobState.NextRunAtUtc, nextRunAtUtc);
                cmd.Add(dialect, ActaSchema.JobState.JobId, jobId);
            },
            ct
        );

    public static Task<int> SetJobCreatedAsync(IDbSession db, long jobId, DateTime createdAtUtc, CancellationToken ct) =>
        ExecuteWriteAsync(
            db,
            "UPDATE {{schema}}.jobs SET created_at_utc = @p_created_at_utc WHERE job_id = @p_job_id",
            (cmd, dialect) =>
            {
                cmd.Add(dialect, ActaSchema.Job.CreatedAtUtc, createdAtUtc);
                cmd.Add(dialect, ActaSchema.Job.JobId, jobId);
            },
            ct
        );

    public static Task<int> SetJobLeaseExpiredAsync(IDbSession db, long jobId, DateTime leaseExpiresAtUtc, CancellationToken ct) =>
        ExecuteWriteAsync(
            db,
            "UPDATE {{schema}}.jobs_state SET lease_expires_at_utc = @p_lease_expires_at_utc, modified_at_utc = {{utc_now}} WHERE job_id = @p_job_id AND leased_by_worker_id IS NOT NULL",
            (cmd, dialect) =>
            {
                cmd.Add(dialect, ActaSchema.JobState.LeaseExpiresAtUtc, leaseExpiresAtUtc);
                cmd.Add(dialect, ActaSchema.JobState.JobId, jobId);
            },
            ct
        );

    public static Task<int> SetCheckpointDueAsync(
        IDbSession db,
        long jobId,
        CheckpointKind kind,
        string checkpointName,
        DateTime dueAtUtc,
        CancellationToken ct
    ) =>
        ExecuteWriteAsync(
            db,
            "UPDATE {{schema}}.checkpoints SET due_at_utc = @p_due_at_utc, modified_at_utc = {{utc_now}} WHERE job_id = @p_job_id AND checkpoint_kind_code = @p_checkpoint_kind_code AND checkpoint_name = @p_checkpoint_name",
            (cmd, dialect) =>
            {
                cmd.Add(dialect, ActaSchema.Checkpoint.DueAtUtc, dueAtUtc);
                cmd.Add(dialect, ActaSchema.Checkpoint.JobId, jobId);
                cmd.Add(dialect, ActaSchema.Checkpoint.CheckpointKindCode, kind);
                cmd.Add(dialect, ActaSchema.Checkpoint.CheckpointName, checkpointName);
            },
            ct
        );

    /// <summary>
    /// Stores a variable on a job that is not executing, or deletes it for a payload of none; false, with nothing written,
    /// when the job executes. The job's row is locked first and held to the commit, as every other writer of a variable
    /// locks it, so no claim starts an attempt meanwhile and the insert after the update meets no other insert. No
    /// execution wrote the value, so the row names none.
    /// </summary>
    public static Task<bool> SetVariableAsync(IDbSession db, long jobId, string name, JobPayload value, CancellationToken ct)
    {
        return db.RunInTransactionAsync(
            async (transaction, token) =>
            {
                // The lock is an update that leaves the row as it was: one text for the three dialects.
                var locked = await ExecuteAsync(
                    db,
                    transaction,
                    "UPDATE {{schema}}.jobs_state SET failure_count = failure_count WHERE job_id = @p_job_id AND job_status_code <> @p_job_status_code",
                    (cmd, dialect) =>
                    {
                        cmd.Add(dialect, ActaSchema.JobState.JobId, jobId);
                        cmd.Add(dialect, ActaSchema.JobState.JobStatusCode, JobStatus.Executing);
                    },
                    token
                );
                if (locked == 0)
                {
                    return false;
                }

                if (value.IsNone)
                {
                    await ExecuteAsync(
                        db,
                        transaction,
                        "DELETE FROM {{schema}}.checkpoints WHERE job_id = @p_job_id AND checkpoint_kind_code = @p_checkpoint_kind_code AND checkpoint_name = @p_checkpoint_name",
                        BindKey,
                        token
                    );
                    return true;
                }

                var updated = await ExecuteAsync(
                    db,
                    transaction,
                    "UPDATE {{schema}}.checkpoints SET value_format_id = @p_value_format_id, value = @p_value, execution_number = NULL, modified_at_utc = {{utc_now}}, version = version + 1 WHERE job_id = @p_job_id AND checkpoint_kind_code = @p_checkpoint_kind_code AND checkpoint_name = @p_checkpoint_name",
                    BindRow,
                    token
                );
                if (updated == 0)
                {
                    await ExecuteAsync(
                        db,
                        transaction,
                        "INSERT INTO {{schema}}.checkpoints (job_id, checkpoint_kind_code, checkpoint_name, value_format_id, value, execution_number, created_at_utc, modified_at_utc, version) VALUES (@p_job_id, @p_checkpoint_kind_code, @p_checkpoint_name, @p_value_format_id, @p_value, NULL, {{utc_now}}, {{utc_now}}, 0)",
                        BindRow,
                        token
                    );
                }

                return true;
            },
            static stored => stored,
            ct
        );

        void BindKey(DbCommand cmd, ISqlDialect dialect)
        {
            cmd.Add(dialect, ActaSchema.Checkpoint.JobId, jobId);
            cmd.Add(dialect, ActaSchema.Checkpoint.CheckpointKindCode, CheckpointKind.Variable);
            cmd.Add(dialect, ActaSchema.Checkpoint.CheckpointName, name);
        }

        void BindRow(DbCommand cmd, ISqlDialect dialect)
        {
            BindKey(cmd, dialect);
            cmd.Add(dialect, ActaSchema.Checkpoint.ValueFormatId, value.Format.Id);
            cmd.Add(dialect, ActaSchema.Checkpoint.Value, value.Data.ToArray());
        }
    }

    public static Task<int> SetScheduleDueAsync(IDbSession db, int scheduleId, DateTime dueAtUtc, CancellationToken ct) =>
        ExecuteWriteAsync(
            db,
            "UPDATE {{schema}}.schedules_state SET next_occurrence_at_utc = @p_next_occurrence_at_utc, next_evaluation_at_utc = @p_next_evaluation_at_utc, modified_at_utc = {{utc_now}} WHERE schedule_id = @p_schedule_id",
            (cmd, dialect) =>
            {
                cmd.Add(dialect, ActaSchema.ScheduleState.NextOccurrenceAtUtc, dueAtUtc);
                cmd.Add(dialect, ActaSchema.ScheduleState.NextEvaluationAtUtc, dueAtUtc);
                cmd.Add(dialect, ActaSchema.ScheduleState.ScheduleId, scheduleId);
            },
            ct
        );

    public static Task<IReadOnlyList<PendingCheckpoint>> ListPendingTimersAsync(IDbSession db, long jobId, CancellationToken ct) =>
        QueryListAsync(
            db,
            "SELECT checkpoint_kind_code, checkpoint_name, due_at_utc FROM {{schema}}.checkpoints WHERE job_id = @p_job_id AND checkpoint_kind_code = @p_checkpoint_kind_code AND checkpoint_status_code = @p_checkpoint_status_code",
            (cmd, dialect) =>
            {
                cmd.Add(dialect, ActaSchema.Checkpoint.JobId, jobId);
                cmd.Add(dialect, ActaSchema.Checkpoint.CheckpointKindCode, CheckpointKind.Timer);
                cmd.Add(dialect, ActaSchema.Checkpoint.CheckpointStatusCode, CheckpointStatus.Pending);
            },
            ReadPendingCheckpoint,
            ct
        );

    public static Task<IReadOnlyList<PendingCheckpoint>> ListPendingWaitsAsync(IDbSession db, long jobId, CancellationToken ct) =>
        QueryListAsync(
            db,
            "SELECT checkpoint_kind_code, checkpoint_name, due_at_utc FROM {{schema}}.checkpoints WHERE job_id = @p_job_id AND (checkpoint_kind_code = @p_kind_signal OR checkpoint_kind_code = @p_kind_child) AND checkpoint_status_code = @p_checkpoint_status_code",
            (cmd, dialect) =>
            {
                cmd.Add(dialect, ActaSchema.Checkpoint.JobId, jobId);
                cmd.Parameters.Add(dialect.CreateParameter(new DbParameterSpec("p_kind_signal", CheckpointKind.Signal, DbKind.Byte)));
                cmd.Parameters.Add(dialect.CreateParameter(new DbParameterSpec("p_kind_child", CheckpointKind.Child, DbKind.Byte)));
                cmd.Add(dialect, ActaSchema.Checkpoint.CheckpointStatusCode, CheckpointStatus.Pending);
            },
            ReadPendingCheckpoint,
            ct
        );

    public static async Task<int> QueryScalarInt32Async(
        IDbSession db,
        string sql,
        Action<DbCommand, ISqlDialect> bind,
        CancellationToken ct
    )
    {
        await using var conn = await db.OpenConnectionAsync(ct);
        await using var cmd = CreateCommand(conn, transaction: null, db, sql, bind);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
    }

    public static async Task<IReadOnlyList<T>> QueryListAsync<T>(
        IDbSession db,
        string sql,
        Action<DbCommand, ISqlDialect> bind,
        Func<DbDataReader, T> map,
        CancellationToken ct
    )
    {
        await using var conn = await db.OpenConnectionAsync(ct);
        await using var cmd = CreateCommand(conn, transaction: null, db, sql, bind);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var list = new List<T>();
        while (await reader.ReadAsync(ct))
        {
            list.Add(map(reader));
        }
        return list;
    }

    public static Task<int> ExecuteWriteAsync(IDbSession db, string sql, Action<DbCommand, ISqlDialect> bind, CancellationToken ct) =>
        db.RunWithRetryAsync(
            async token =>
            {
                await using var conn = await db.OpenConnectionAsync(token);
                await using var transaction = await conn.BeginTransactionAsync(token);
                await using var cmd = CreateCommand(conn, transaction, db, sql, bind);
                var affected = await cmd.ExecuteNonQueryAsync(token);
                await transaction.CommitAsync(token);
                return affected;
            },
            ct
        );

    private static async Task<int> ExecuteAsync(
        IDbSession db,
        DbTransaction transaction,
        string sql,
        Action<DbCommand, ISqlDialect> bind,
        CancellationToken ct
    )
    {
        await using var cmd = CreateCommand(transaction.Connection!, transaction, db, sql, bind);
        return await cmd.ExecuteNonQueryAsync(ct);
    }

    private static PendingCheckpoint ReadPendingCheckpoint(DbDataReader r) =>
        new(
            CheckpointKindExtensions.FromId(Convert.ToByte(r.GetValue(0), CultureInfo.InvariantCulture)),
            r.GetString(1),
            r.IsDBNull(2) ? null : DbCellCoercion.GetDateTimeUtc(r, 2)
        );

    private static DbCommand CreateCommand(
        DbConnection connection,
        DbTransaction? transaction,
        IDbSession db,
        string sql,
        Action<DbCommand, ISqlDialect> bind
    )
    {
        var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = SchemaQualifier.Render(
            sql.Replace("{{utc_now}}", UtcNowSql(db.Provider), StringComparison.Ordinal),
            db.Provider,
            db.Schema
        );
        bind(cmd, db.Dialect);
        return cmd;
    }

    private static string UtcNowSql(DbProvider provider) =>
        provider switch
        {
            DbProvider.SqlServer => "SYSUTCDATETIME()",
            DbProvider.Sqlite => "CAST(unixepoch('now', 'subsec') * 1000 AS INTEGER)",
            _ => "now()",
        };
}
