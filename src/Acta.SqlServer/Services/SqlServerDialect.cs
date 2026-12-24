using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using System.Globalization;
using Microsoft.Data.SqlClient;

namespace Acta.SqlServer;

/// <summary>
/// SQL Server <see cref="ISqlDialect"/>: connection creation, generic parameter coercion, and
/// routine invocation. Feature stores own their command shapes and bind provider parameters directly.
/// </summary>
internal sealed class SqlServerDialect : ISqlDialect
{
    private const int DefaultConnectTimeoutSeconds = 30;

    private readonly ConcurrentDictionary<string, string> _effectiveConnectionStrings = new(StringComparer.Ordinal);

    public DbProvider Provider => DbProvider.SqlServer;

    public string DialectToken => "mssql";

    /// <summary>
    /// 1205: deadlock victim. 51205: a routine's application lock was refused, which <c>sp_getapplock</c> reports by
    /// return code, deadlock victim included, instead of raising 1205; or a write lost a new unique key to another
    /// writer; or a clear of a job's state found a signal or a child latch stored since it read the job's checkpoint
    /// names. 2801: an installed routine changed during concurrent bootstrap.
    /// </summary>
    public bool IsTransientConflict(Exception exception) => exception is SqlException { Number: 1205 or 51205 or 2801 };

    /// <summary>
    /// A token-cancelled command surfaces as SqlException Number 0 ("A severe error occurred on the
    /// current command") at severity Class 11, the attention signal. 3980 ("the batch is aborted" by
    /// a client abort signal) is an unambiguous cancellation code. Number 0 is SqlClient's catch-all
    /// for a severe error, so a connection-fatal fault (KILL, transport reset) can also carry it, but
    /// at Class 20+; excluding the fatal classes keeps a genuine transport fault racing a cancelled
    /// token surfacing as the error it is. The retry funnel consults this only under a cancelled token.
    /// </summary>
    public bool IsCancellation(Exception exception) =>
        exception is SqlException { Number: 3980 } or SqlException { Number: 0, Class: < 20 };

    public DbConnection CreateConnection(string connectionString) =>
        new SqlConnection(
            string.IsNullOrWhiteSpace(connectionString)
                ? connectionString
                : _effectiveConnectionStrings.GetOrAdd(connectionString, static cs => ApplyConnectionDefaults(cs))
        );

    /// <summary>
    /// Acta's connection-string default, kept when the string sets it: <c>Connect Timeout=30</c>, the wait for a
    /// connection, as long as the default command timeout where SqlClient's own is 15 seconds.
    /// </summary>
    internal static string ApplyConnectionDefaults(string connectionString)
    {
        var builder = new SqlConnectionStringBuilder(connectionString);
        if (builder.ShouldSerialize("Connect Timeout"))
        {
            return connectionString;
        }

        builder.ConnectTimeout = DefaultConnectTimeoutSeconds;
        return builder.ConnectionString;
    }

    public bool OwnsConnection(DbConnection connection) => connection is SqlConnection;

    public ValueTask<bool> ReadPayloadRowAsync(DbDataReader reader, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return new(reader.Read());
    }

    public DbParameter CreateParameter(DbParameterSpec spec)
    {
        DbParams.Validate(spec);
        var parameter = new SqlParameter { ParameterName = "@" + spec.Name, SqlDbType = MapKind(spec) };

        if (spec.Size is { } size)
        {
            parameter.Size = size;
        }
        else if (spec.Kind == DbKind.BinaryPayload)
        {
            // Unsized, SqlClient declares varbinary at each value's own length, so an inline statement
            // compiles one plan per payload length; max gives every call one declaration.
            parameter.Size = -1;
        }

        parameter.Value = DbParams.Coerce(spec);
        return parameter;
    }

    public void ConfigureRoutineCommand(DbCommand command, string schema, string routineName)
    {
        SqlIdentifierSyntax.ValidateBareIdentifier(routineName, nameof(routineName));
        command.CommandText = $"{schema}.{routineName}";
        command.CommandType = CommandType.StoredProcedure;
    }

    private static SqlDbType MapKind(DbParameterSpec parameter) =>
        parameter.Kind switch
        {
            DbKind.Boolean => SqlDbType.Bit,
            DbKind.Byte => SqlDbType.TinyInt,
            DbKind.Int16 => SqlDbType.SmallInt,
            DbKind.Int32 => SqlDbType.Int,
            DbKind.Int64 => SqlDbType.BigInt,
            DbKind.Guid => SqlDbType.UniqueIdentifier,
            DbKind.UtcInstant => SqlDbType.DateTime2,
            DbKind.AsciiString => SqlDbType.VarChar,
            DbKind.UnicodeString => SqlDbType.NVarChar,
            DbKind.BinaryPayload => SqlDbType.VarBinary,
            _ => throw new InvalidOperationException($"Unmapped DbKind '{parameter.Kind}' for SqlServer parameter '{parameter.Name}'."),
        };

    /// <summary>
    /// JSON array text the procedure expands with OPENJSON. An empty set binds NULL, which skips the
    /// expansion, leaves the count at zero, and so settles the claim's filter term before any
    /// <c>jobs</c> lookup.
    /// </summary>
    public void BindExcludedDefinitionIds(DbCommand command, int[]? definitionIds) =>
        AddScalar(
            (SqlCommand)command,
            "@p_excluded_definition_ids",
            SqlDbType.NVarChar,
            (object?)DbParams.JsonIdArray(definitionIds) ?? DBNull.Value
        );

    public void BindHeldLeases(
        DbCommand command,
        IReadOnlyList<(long JobId, long ExecutionNumber)> executions,
        IReadOnlyList<LockToken> locks
    )
    {
        var sql = (SqlCommand)command;
        AddScalar(sql, "@p_executions", SqlDbType.NVarChar, DbParams.JsonExecutions(executions));
        AddScalar(sql, "@p_locks", SqlDbType.NVarChar, DbParams.JsonHeldLocks(locks));
    }

    public void BindCompleteExecutions(DbCommand command, CompleteExecutionsCommand request, string schema)
    {
        var sql = (SqlCommand)command;
        AddParameter(
            sql,
            "@p_batch",
            SqlDbType.Structured,
            SqlServerTableParameters.BuildCompleteExecutionsRecords(request.Completions),
            typeName: $"{schema}.complete_executions"
        );
        AddParameter(sql, "@p_plain", SqlDbType.Bit, request.IsPlain);
    }

    public void BindEnqueueJobs(DbCommand command, IReadOnlyList<JobEnqueueValues> rows, IReadOnlyList<Guid> jobRefs, string schema)
    {
        var sql = (SqlCommand)command;
        var tagRecords = SqlServerTableParameters.BuildTagRecords(rows);

        AddParameter(
            sql,
            "@p_batch",
            SqlDbType.Structured,
            SqlServerTableParameters.BuildBatchRecords(rows, jobRefs),
            typeName: $"{schema}.enqueue_jobs"
        );
        AddParameter(sql, "@p_tags", SqlDbType.Structured, tagRecords, typeName: $"{schema}.enqueue_tags");
        AddScalar(sql, "@p_has_tags", SqlDbType.Bit, tagRecords is not null);
    }

    public void BindEnqueueJob(DbCommand command, JobEnqueueValues row, Guid jobRef, string schema)
    {
        var sql = (SqlCommand)command;
        var tagRecords = SqlServerTableParameters.BuildTagRecords([row]);
        AddScalar(sql, "@p_job_ref", SqlDbType.UniqueIdentifier, jobRef);
        AddScalar(sql, "@p_namespace_name", SqlDbType.VarChar, row.NamespaceName);
        AddScalar(sql, "@p_job_name", SqlDbType.VarChar, row.JobName);
        AddScalar(sql, "@p_idempotency_key", SqlDbType.NVarChar, (object?)row.IdempotencyKey ?? DBNull.Value);
        AddScalar(sql, "@p_correlation_key", SqlDbType.NVarChar, (object?)row.CorrelationKey ?? DBNull.Value);
        AddScalar(
            sql,
            "@p_job_priority_code_override",
            SqlDbType.TinyInt,
            row.PriorityOverride is { } priority ? (byte)priority : DBNull.Value
        );
        AddScalar(sql, "@p_input_format_id", SqlDbType.TinyInt, row.Input.Format.Id);
        AddScalar(sql, "@p_input", SqlDbType.VarBinary, row.Input.Format.IsNone ? DBNull.Value : DbParams.OwnedBytes(row.Input.Data));
        AddScalar(sql, "@p_concurrency_key", SqlDbType.NVarChar, (object?)row.ConcurrencyKey ?? DBNull.Value);
        AddScalar(sql, "@p_next_run_at_utc", SqlDbType.DateTime2, row.NextRunAtUtc is { } nextRun ? DbParams.ToUtc(nextRun) : DBNull.Value);
        AddScalar(sql, "@p_delay_seconds", SqlDbType.Int, (object?)row.DelaySeconds ?? DBNull.Value);
        AddScalar(sql, "@p_parent_job_id", SqlDbType.BigInt, (object?)row.ParentJobId ?? DBNull.Value);
        AddScalar(sql, "@p_tenant_name", SqlDbType.VarChar, (object?)row.TenantName ?? DBNull.Value);
        AddScalar(sql, "@p_tenant_override", SqlDbType.Bit, row.OverrideParentTenant);
        AddScalar(sql, "@p_lane_name", SqlDbType.VarChar, (object?)row.Lane ?? DBNull.Value);
        AddParameter(sql, "@p_tags", SqlDbType.Structured, tagRecords, typeName: $"{schema}.enqueue_tags");
        AddScalar(sql, "@p_has_tags", SqlDbType.Bit, tagRecords is not null);
    }

    private static void AddScalar(SqlCommand command, string name, SqlDbType type, object value) =>
        command.Parameters.Add(
            new SqlParameter
            {
                ParameterName = name,
                SqlDbType = type,
                Value = value,
            }
        );

    public void BindRegisterDefinitions(DbCommand command, int namespaceId, IReadOnlyList<DefinitionValues> rows, string schema)
    {
        var sql = (SqlCommand)command;
        AddParameter(sql, "@p_namespace_id", SqlDbType.Int, namespaceId);
        AddParameter(
            sql,
            "@p_definitions",
            SqlDbType.Structured,
            SqlServerTableParameters.BuildDefinitionRecords(rows),
            typeName: $"{schema}.register_definitions"
        );
    }

    public void BindRegisterSchedules(
        DbCommand command,
        IReadOnlyList<DefinitionSchedules> definitions,
        IReadOnlyList<Guid> slotRefs,
        string schema
    )
    {
        var sql = (SqlCommand)command;
        AddParameter(
            sql,
            "@p_definitions",
            SqlDbType.Structured,
            SqlServerTableParameters.BuildSlotRecords(definitions, slotRefs),
            typeName: $"{schema}.register_slots"
        );
        AddParameter(
            sql,
            "@p_schedules",
            SqlDbType.Structured,
            SqlServerTableParameters.BuildScheduleUpsertRecords(definitions),
            typeName: $"{schema}.register_schedules"
        );
    }

    public void BindPublishCalendar(DbCommand command, IReadOnlyList<PublishCalendarValues> rows) =>
        AddParameter((SqlCommand)command, "@p_rows", SqlDbType.NVarChar, PublishCalendarJson.Rows(rows, static (writer, name, value) =>
            {
                if (value is { } instant)
                {
                    writer.WriteString(name, DbParams.ToUtc(instant).ToString("yyyy-MM-ddTHH:mm:ss.fff", CultureInfo.InvariantCulture));
                }
                else
                {
                    writer.WriteNull(name);
                }
            }), size: -1);

    public void BindAdmitScheduleFirings(DbCommand command, AdmitScheduleFiringsCommand request)
    {
        var sql = (SqlCommand)command;
        AddParameter(sql, "@p_groups", SqlDbType.NVarChar, AdmitScheduleFiringsJson.Groups(request), size: -1);
        AddParameter(sql, "@p_rows", SqlDbType.NVarChar, AdmitScheduleFiringsJson.Rows(request, static (writer, name, value) =>
            {
                if (value is { } instant)
                {
                    writer.WriteString(name, DbParams.ToUtc(instant).ToString("yyyy-MM-ddTHH:mm:ss.fff", CultureInfo.InvariantCulture));
                }
                else
                {
                    writer.WriteNull(name);
                }
            }), size: -1);
    }

    private static void AddParameter(
        SqlCommand command,
        string name,
        SqlDbType type,
        object? value,
        int? size = null,
        string? typeName = null
    )
    {
        var parameter = new SqlParameter
        {
            ParameterName = name,
            SqlDbType = type,
            Value = value,
        };
        if (size is { } parameterSize)
        {
            parameter.Size = parameterSize;
        }
        if (typeName is not null)
        {
            parameter.TypeName = typeName;
        }
        command.Parameters.Add(parameter);
    }
}
