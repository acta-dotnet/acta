using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Text;
using Npgsql;
using NpgsqlTypes;

namespace Acta.Postgres;

/// <summary>
/// PostgreSQL <see cref="ISqlDialect"/>: connection creation, generic parameter coercion, and
/// routine invocation. Feature stores own their command shapes and bind provider parameters directly.
/// </summary>
internal sealed class PostgresDialect : ISqlDialect
{
    public DbProvider Provider => DbProvider.Postgres;

    public string DialectToken => "pg";

    /// <summary>
    /// YugabyteDB and CockroachDB answer a serialization failure in normal running, also under READ COMMITTED.
    /// YugabyteDB can also refuse COMMIT with XX000 when a read-restart reaches commit. The server does not
    /// apply the transaction, so retrying the owned attempt is safe.
    /// </summary>
    public bool IsTransientConflict(Exception exception) =>
        exception is PostgresException pg
        && (
            pg.SqlState is PostgresErrorCodes.DeadlockDetected or PostgresErrorCodes.SerializationFailure
            || (
                pg.SqlState == PostgresErrorCodes.InternalError
                && pg.MessageText?.Contains("Commit of transaction that requires restart is not allowed", StringComparison.Ordinal) == true
            )
        );

    public DbConnection CreateConnection(string connectionString) => new NpgsqlConnection(connectionString);

    public ValueTask VerifyOwnedConnectionAsync(DbConnection connection, CancellationToken ct) =>
        EnsureCockroachReadCommittedAsync((NpgsqlConnection)connection, ct);

    /// <summary>
    /// Refuses a CockroachDB session whose default isolation level is not READ COMMITTED: under SERIALIZABLE,
    /// CockroachDB ignores <c>FOR SHARE</c> row locks (silently breaking execution fences) and rejects laned enqueues.
    /// Non-CockroachDB servers return immediately with zero round trips.
    /// </summary>
    internal static async ValueTask EnsureCockroachReadCommittedAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        if (!IsCockroachDb(connection))
        {
            return;
        }

        await using var cmd = new NpgsqlCommand("SHOW transaction_isolation", connection);
        var isolation = await cmd.ExecuteScalarAsync(ct) as string;
        if (!string.Equals(isolation, "read committed", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"CockroachDB session transaction_isolation is '{isolation ?? "(unknown)"}', "
                    + "but Acta requires READ COMMITTED on CockroachDB (SERIALIZABLE ignores FOR SHARE execution "
                    + "fences and refuses laned enqueues). Add 'Options=-c default_transaction_isolation=read\\ committed' "
                    + "to the connection string, or set default_transaction_isolation = 'read committed' on the database "
                    + "or role (with cluster setting sql.txn.read_committed_isolation.enabled = true)."
            );
        }
    }

    public bool OwnsConnection(DbConnection connection) => connection is NpgsqlConnection;

    /// <summary>
    /// A block on CockroachDB (which refuses a transaction-local setting in an implicit batch) and on YugabyteDB for
    /// multi-statement inline writes (so each split statement runs with query-layer retries inside one transaction);
    /// none on PostgreSQL. Both servers identify themselves in startup parameters, so the check costs no round trip.
    /// </summary>
    public DbTransaction? BeginInlineWriteTransaction(DbConnection connection, bool multiStatement) =>
        IsCockroachDb(connection) || (multiStatement && IsYugabyteDb(connection)) ? connection.BeginTransaction() : null;

    public bool SplitInlineStatements(DbConnection connection) => IsYugabyteDb(connection);

    private static bool IsCockroachDb(DbConnection connection) =>
        ((NpgsqlConnection)connection).PostgresParameters.ContainsKey("crdb_version");

    private static bool IsYugabyteDb(DbConnection connection) =>
        ((NpgsqlConnection)connection).PostgresParameters.TryGetValue("server_version", out var version)
        && version.Contains("-YB-", StringComparison.OrdinalIgnoreCase);

    public DbParameter CreateParameter(DbParameterSpec spec)
    {
        DbParams.Validate(spec);
        var coercedValue = DbParams.Coerce(spec);
        var parameter = new NpgsqlParameter { ParameterName = "@" + spec.Name, NpgsqlDbType = MapKind(spec) };

        if (spec.Size is { } size)
        {
            parameter.Size = size;
        }

        parameter.Value = coercedValue is byte value ? (object)(short)value : coercedValue;
        return parameter;
    }

    public void ConfigureRoutineCommand(DbCommand command, string schema, string routineName)
    {
        SqlIdentifierSyntax.ValidateBareIdentifier(routineName, nameof(routineName));

        // PostgreSQL functions returning TABLE are invoked via SELECT *. Store parameters are emitted
        // in insertion order because function arguments are positional; parameter names still select
        // each NpgsqlParameter value during substitution.
        var text = new StringBuilder("SELECT * FROM ");
        text.Append(schema);
        text.Append('.');
        text.Append(routineName);
        text.Append('(');
        for (var i = 0; i < command.Parameters.Count; i++)
        {
            if (i > 0)
            {
                text.Append(", ");
            }

            var parameterName = command.Parameters[i].ParameterName.AsSpan().TrimStart('@');
            text.Append('@');
            text.Append(parameterName);
        }
        text.Append(')');

        command.CommandText = text.ToString();
        command.CommandType = CommandType.Text;
    }

    private static NpgsqlDbType MapKind(DbParameterSpec parameter) =>
        parameter.Kind switch
        {
            DbKind.Boolean => NpgsqlDbType.Boolean,
            DbKind.Byte => NpgsqlDbType.Smallint,
            DbKind.Int16 => NpgsqlDbType.Smallint,
            DbKind.Int32 => NpgsqlDbType.Integer,
            DbKind.Int64 => NpgsqlDbType.Bigint,
            DbKind.Guid => NpgsqlDbType.Uuid,
            DbKind.UtcInstant => NpgsqlDbType.TimestampTz,
            DbKind.AsciiString => NpgsqlDbType.Varchar,
            DbKind.UnicodeString => NpgsqlDbType.Varchar,
            DbKind.BinaryPayload => NpgsqlDbType.Bytea,
            _ => throw new InvalidOperationException($"Unmapped DbKind '{parameter.Kind}' for Postgres parameter '{parameter.Name}'."),
        };

    /// <summary>
    /// Bound as an empty array rather than NULL: the routine short-circuits on <c>cardinality</c>, which
    /// a NULL answers NULL for, so the term would then reach the <c>jobs</c> lookup on every row to
    /// arrive at the same "no filter" answer.
    /// </summary>
    public void BindExcludedDefinitionIds(DbCommand command, int[]? definitionIds) =>
        AddArray((NpgsqlCommand)command, "@p_excluded_definition_ids", NpgsqlDbType.Integer, definitionIds ?? []);

    public void BindHeldLeases(
        DbCommand command,
        IReadOnlyList<(long JobId, long ExecutionNumber)> executions,
        IReadOnlyList<LockToken> locks
    )
    {
        var postgres = (NpgsqlCommand)command;
        AddArray(postgres, "@p_job_ids", NpgsqlDbType.Bigint, executions.Select(e => e.JobId).ToArray());
        AddArray(postgres, "@p_execution_numbers", NpgsqlDbType.Bigint, executions.Select(e => e.ExecutionNumber).ToArray());
        AddArray(postgres, "@p_lock_kind_codes", NpgsqlDbType.Smallint, locks.Select(l => (short)l.Kind).ToArray());
        AddArray(postgres, "@p_lock_keys", NpgsqlDbType.Varchar, locks.Select(l => l.Key).ToArray());
        AddArray(postgres, "@p_lock_slots", NpgsqlDbType.Bigint, locks.Select(l => l.Slot).ToArray());
        AddArray(postgres, "@p_hold_tokens", NpgsqlDbType.Uuid, locks.Select(l => l.HoldToken).ToArray());
    }

    public void BindEnqueueJobs(DbCommand command, IReadOnlyList<JobEnqueueValues> rows, IReadOnlyList<Guid> jobRefs, string schema)
    {
        var postgres = (NpgsqlCommand)command;
        var count = rows.Count;
        var ordinals = new int[count];
        var jobRefValues = new Guid[count];
        var namespaceNames = new string[count];
        var jobNames = new string[count];
        var idempotencyKeys = new string?[count];
        var correlationKeys = new string?[count];
        var priorityOverrides = new short?[count];
        var inputFormatIds = new short[count];
        var inputs = new byte[]?[count];
        var concurrencyKeys = new string?[count];
        var nextRunAtUtcs = new DateTime?[count];
        var delaySeconds = new int?[count];
        var parentIds = new long?[count];
        var tenantNames = new string?[count];
        var tenantOverrides = new bool[count];

        for (var i = 0; i < count; i++)
        {
            var row = rows[i];
            ordinals[i] = i;
            jobRefValues[i] = jobRefs[i];
            namespaceNames[i] = row.NamespaceName;
            jobNames[i] = row.JobName;
            idempotencyKeys[i] = row.IdempotencyKey;
            correlationKeys[i] = row.CorrelationKey;
            priorityOverrides[i] = row.PriorityOverride is { } priority ? (short)priority : null;
            inputFormatIds[i] = row.Input.Format.Id;
            inputs[i] = row.Input.Format.IsNone ? null : row.Input.Data.ToArray();
            concurrencyKeys[i] = row.ConcurrencyKey;
            nextRunAtUtcs[i] = row.NextRunAtUtc is { } nextRun ? DbParams.ToUtc(nextRun) : null;
            delaySeconds[i] = row.DelaySeconds;
            parentIds[i] = row.ParentJobId;
            tenantNames[i] = row.TenantName;
            tenantOverrides[i] = row.OverrideParentTenant;
        }

        AddArray(postgres, "@p_b_ordinal", NpgsqlDbType.Integer, ordinals);
        AddArray(postgres, "@p_b_job_ref", NpgsqlDbType.Uuid, jobRefValues);
        AddArray(postgres, "@p_b_namespace_name", NpgsqlDbType.Varchar, namespaceNames);
        AddArray(postgres, "@p_b_job_name", NpgsqlDbType.Varchar, jobNames);
        AddArray(postgres, "@p_b_idempotency_key", NpgsqlDbType.Varchar, idempotencyKeys);
        AddArray(postgres, "@p_b_correlation_key", NpgsqlDbType.Varchar, correlationKeys);
        AddArray(postgres, "@p_b_job_priority_code_override", NpgsqlDbType.Smallint, priorityOverrides);
        AddArray(postgres, "@p_b_input_format_id", NpgsqlDbType.Smallint, inputFormatIds);
        AddArray(postgres, "@p_b_input", NpgsqlDbType.Bytea, inputs);
        AddArray(postgres, "@p_b_concurrency_key", NpgsqlDbType.Varchar, concurrencyKeys);
        AddArray(postgres, "@p_b_next_run_at_utc", NpgsqlDbType.TimestampTz, nextRunAtUtcs);
        AddArray(postgres, "@p_b_delay_seconds", NpgsqlDbType.Integer, delaySeconds);
        AddArray(postgres, "@p_b_parent_job_id", NpgsqlDbType.Bigint, parentIds);
        AddArray(postgres, "@p_b_tenant_name", NpgsqlDbType.Varchar, tenantNames);
        AddArray(postgres, "@p_b_tenant_override", NpgsqlDbType.Boolean, tenantOverrides);

        var tagCount = rows.Sum(row => row.Tags?.Count ?? 0);
        var tagOrdinals = new int[tagCount];
        var tagNames = new string[tagCount];
        var tagValues = new string?[tagCount];
        var tagValueSearches = new string?[tagCount];
        var tagIndex = 0;
        for (var i = 0; i < count; i++)
        {
            if (rows[i].Tags is not { Count: > 0 } tags)
            {
                continue;
            }

            foreach (var tag in tags)
            {
                tagOrdinals[tagIndex] = i;
                tagNames[tagIndex] = tag.Name;
                tagValues[tagIndex] = tag.Value;
                tagValueSearches[tagIndex] = TagValueSearch.Normalize(tag.Value);
                tagIndex++;
            }
        }

        AddArray(postgres, "@p_tag_ordinal", NpgsqlDbType.Integer, tagOrdinals);
        AddArray(postgres, "@p_tag_name", NpgsqlDbType.Varchar, tagNames);
        AddArray(postgres, "@p_tag_value", NpgsqlDbType.Varchar, tagValues);
        AddArray(postgres, "@p_tag_value_search", NpgsqlDbType.Varchar, tagValueSearches);
        AddArray(postgres, "@p_b_lane_name", NpgsqlDbType.Varchar, rows.Select(row => row.Lane).ToArray());
    }

    public void BindEnqueueJob(DbCommand command, JobEnqueueValues row, Guid jobRef, string schema)
    {
        var postgres = (NpgsqlCommand)command;
        AddScalar(postgres, "@p_job_ref", NpgsqlDbType.Uuid, jobRef);
        AddScalar(postgres, "@p_namespace_name", NpgsqlDbType.Varchar, row.NamespaceName);
        AddScalar(postgres, "@p_job_name", NpgsqlDbType.Varchar, row.JobName);
        AddScalar(postgres, "@p_idempotency_key", NpgsqlDbType.Varchar, (object?)row.IdempotencyKey ?? DBNull.Value);
        AddScalar(postgres, "@p_correlation_key", NpgsqlDbType.Varchar, (object?)row.CorrelationKey ?? DBNull.Value);
        AddScalar(
            postgres,
            "@p_job_priority_code_override",
            NpgsqlDbType.Smallint,
            row.PriorityOverride is { } priority ? (short)priority : DBNull.Value
        );
        AddScalar(postgres, "@p_input_format_id", NpgsqlDbType.Smallint, (short)row.Input.Format.Id);
        AddScalar(postgres, "@p_input", NpgsqlDbType.Bytea, row.Input.Format.IsNone ? DBNull.Value : row.Input.Data.ToArray());
        AddScalar(postgres, "@p_concurrency_key", NpgsqlDbType.Varchar, (object?)row.ConcurrencyKey ?? DBNull.Value);
        AddScalar(
            postgres,
            "@p_next_run_at_utc",
            NpgsqlDbType.TimestampTz,
            row.NextRunAtUtc is { } nextRun ? DbParams.ToUtc(nextRun) : DBNull.Value
        );
        AddScalar(postgres, "@p_delay_seconds", NpgsqlDbType.Integer, (object?)row.DelaySeconds ?? DBNull.Value);
        AddScalar(postgres, "@p_parent_job_id", NpgsqlDbType.Bigint, (object?)row.ParentJobId ?? DBNull.Value);
        AddScalar(postgres, "@p_tenant_name", NpgsqlDbType.Varchar, (object?)row.TenantName ?? DBNull.Value);
        AddScalar(postgres, "@p_tenant_override", NpgsqlDbType.Boolean, row.OverrideParentTenant);

        var tagCount = row.Tags?.Count ?? 0;
        var tagNames = new string[tagCount];
        var tagValues = new string?[tagCount];
        var tagValueSearches = new string?[tagCount];
        for (var i = 0; i < tagCount; i++)
        {
            tagNames[i] = row.Tags![i].Name;
            tagValues[i] = row.Tags[i].Value;
            tagValueSearches[i] = TagValueSearch.Normalize(row.Tags[i].Value);
        }

        AddArray(postgres, "@p_tag_name", NpgsqlDbType.Varchar, tagNames);
        AddArray(postgres, "@p_tag_value", NpgsqlDbType.Varchar, tagValues);
        AddArray(postgres, "@p_tag_value_search", NpgsqlDbType.Varchar, tagValueSearches);
        AddScalar(postgres, "@p_lane_name", NpgsqlDbType.Varchar, (object?)row.Lane ?? DBNull.Value);
    }

    public void BindRegisterDefinitions(DbCommand command, int namespaceId, IReadOnlyList<DefinitionValues> rows, string schema)
    {
        var postgres = (NpgsqlCommand)command;
        var count = rows.Count;
        var names = new string[count];
        var priorityCodes = new short[count];
        var maxAttempts = new int[count];
        var concurrencyLimits = new int?[count];
        var rateLimits = new string?[count];
        var rateNames = new string?[count];
        var backoff = new string[count];
        var executionTimeout = new int[count];
        var deadlineSeconds = new int[count];
        var deadlineBehavior = new short[count];
        var jobRetention = new int[count];
        var inputTypeNames = new string[count];
        var resultTypeNames = new string?[count];
        var inputFormatIds = new short[count];
        var inputFormatNames = new string[count];
        var resultFormatIds = new short[count];
        var resultFormatNames = new string[count];
        var eventRecordingCodes = new short[count];
        var alertProfileCodes = new short[count];
        var firingFailurePolicyCodes = new short[count];
        var scheduledDeliveryCodes = new short[count];
        var defaultInputFormatIds = new short[count];
        var defaultInputs = new byte[]?[count];
        var tenantRequirementCodes = new short[count];
        var alertChannelNames = new string?[count];
        var runbookUrls = new string?[count];
        var displayNames = new string?[count];
        var descriptions = new string?[count];
        var definitionHashes = new string[count];

        for (var i = 0; i < count; i++)
        {
            var row = rows[i];
            names[i] = row.DefinitionName;
            priorityCodes[i] = row.JobPriorityCode;
            maxAttempts[i] = row.MaxAttempts;
            concurrencyLimits[i] = row.ConcurrencyLimit;
            rateLimits[i] = row.RateLimit;
            rateNames[i] = row.RateName;
            backoff[i] = row.Backoff;
            executionTimeout[i] = row.ExecutionTimeoutSeconds;
            deadlineSeconds[i] = row.DeadlineSeconds;
            deadlineBehavior[i] = row.DeadlineBehaviorCode;
            jobRetention[i] = row.JobRetentionSeconds;
            inputTypeNames[i] = row.InputTypeName;
            resultTypeNames[i] = row.ResultTypeName;
            inputFormatIds[i] = row.InputFormatId;
            inputFormatNames[i] = row.InputFormatName;
            resultFormatIds[i] = row.ResultFormatId;
            resultFormatNames[i] = row.ResultFormatName;
            eventRecordingCodes[i] = row.EventRecordingCode;
            alertProfileCodes[i] = row.AlertProfileCode;
            firingFailurePolicyCodes[i] = row.FiringFailurePolicyCode;
            scheduledDeliveryCodes[i] = row.ScheduledDeliveryCode;
            defaultInputFormatIds[i] = row.DefaultInputFormatId;
            defaultInputs[i] = row.DefaultInputFormatId == 0 ? null : row.DefaultInput.ToArray();
            tenantRequirementCodes[i] = row.TenantRequirementCode;
            alertChannelNames[i] = row.AlertChannelName;
            runbookUrls[i] = row.RunbookUrl;
            displayNames[i] = row.DisplayName;
            descriptions[i] = row.Description;
            definitionHashes[i] = row.DefinitionHash;
        }

        AddScalar(postgres, "@p_namespace_id", NpgsqlDbType.Integer, namespaceId);
        AddArray(postgres, "@p_d_definition_name", NpgsqlDbType.Varchar, names);
        AddArray(postgres, "@p_d_job_priority_code", NpgsqlDbType.Smallint, priorityCodes);
        AddArray(postgres, "@p_d_max_attempts", NpgsqlDbType.Integer, maxAttempts);
        AddArray(postgres, "@p_d_concurrency_limit", NpgsqlDbType.Integer, concurrencyLimits);
        AddArray(postgres, "@p_d_rate_limit", NpgsqlDbType.Varchar, rateLimits);
        AddArray(postgres, "@p_d_rate_name", NpgsqlDbType.Varchar, rateNames);
        AddArray(postgres, "@p_d_backoff", NpgsqlDbType.Varchar, backoff);
        AddArray(postgres, "@p_d_execution_timeout", NpgsqlDbType.Integer, executionTimeout);
        AddArray(postgres, "@p_d_deadline_seconds", NpgsqlDbType.Integer, deadlineSeconds);
        AddArray(postgres, "@p_d_deadline_behavior", NpgsqlDbType.Smallint, deadlineBehavior);
        AddArray(postgres, "@p_d_job_retention", NpgsqlDbType.Integer, jobRetention);
        AddArray(postgres, "@p_d_input_type_name", NpgsqlDbType.Varchar, inputTypeNames);
        AddArray(postgres, "@p_d_result_type_name", NpgsqlDbType.Varchar, resultTypeNames);
        AddArray(postgres, "@p_d_input_format_id", NpgsqlDbType.Smallint, inputFormatIds);
        AddArray(postgres, "@p_d_input_format_name", NpgsqlDbType.Varchar, inputFormatNames);
        AddArray(postgres, "@p_d_result_format_id", NpgsqlDbType.Smallint, resultFormatIds);
        AddArray(postgres, "@p_d_result_format_name", NpgsqlDbType.Varchar, resultFormatNames);
        AddArray(postgres, "@p_d_event_recording_code", NpgsqlDbType.Smallint, eventRecordingCodes);
        AddArray(postgres, "@p_d_alert_profile_code", NpgsqlDbType.Smallint, alertProfileCodes);
        AddArray(postgres, "@p_d_firing_failure_policy_code", NpgsqlDbType.Smallint, firingFailurePolicyCodes);
        AddArray(postgres, "@p_d_scheduled_delivery_code", NpgsqlDbType.Smallint, scheduledDeliveryCodes);
        AddArray(postgres, "@p_d_default_input_format_id", NpgsqlDbType.Smallint, defaultInputFormatIds);
        AddArray(postgres, "@p_d_default_input", NpgsqlDbType.Bytea, defaultInputs);
        AddArray(postgres, "@p_d_tenant_requirement", NpgsqlDbType.Smallint, tenantRequirementCodes);
        AddArray(postgres, "@p_d_alert_channel_name", NpgsqlDbType.Varchar, alertChannelNames);
        AddArray(postgres, "@p_d_runbook_url", NpgsqlDbType.Varchar, runbookUrls);
        AddArray(postgres, "@p_d_display_name", NpgsqlDbType.Varchar, displayNames);
        AddArray(postgres, "@p_d_description", NpgsqlDbType.Varchar, descriptions);
        AddArray(postgres, "@p_d_definition_hash", NpgsqlDbType.Varchar, definitionHashes);
        AddArray(postgres, "@p_d_lane_name", NpgsqlDbType.Varchar, rows.Select(row => row.LaneName).ToArray());
        AddArray(postgres, "@p_d_manifest", NpgsqlDbType.Text, rows.Select(row => row.Manifest).ToArray());
        AddArray(postgres, "@p_d_input_template_json", NpgsqlDbType.Text, rows.Select(row => row.InputTemplateJson).ToArray());
    }

    public void BindRegisterSchedules(
        DbCommand command,
        IReadOnlyList<DefinitionSchedules> definitions,
        IReadOnlyList<Guid> slotRefs,
        string schema
    )
    {
        var postgres = (NpgsqlCommand)command;
        var definitionCount = definitions.Count;
        var jobRefs = new Guid[definitionCount];
        var definitionIds = new int[definitionCount];
        var inputFormatIds = new short[definitionCount];
        byte[]?[] inputs = new byte[definitionCount][];
        var scheduledDeliveries = new short[definitionCount];
        var scheduleCount = 0;
        for (var i = 0; i < definitionCount; i++)
        {
            var definition = definitions[i];
            jobRefs[i] = slotRefs[i];
            definitionIds[i] = definition.DefinitionId;
            inputFormatIds[i] = definition.InputFormatId;
            inputs[i] = definition.InputFormatId == JobPayloadFormat.None.Id ? null : definition.Input.ToArray();
            scheduledDeliveries[i] = (short)definition.ScheduledDelivery;
            scheduleCount += definition.Schedules.Count;
        }

        var scheduleDefinitionIds = new int[scheduleCount];
        var scheduleNames = new string[scheduleCount];
        var expressions = new string[scheduleCount];
        var timeZones = new string[scheduleCount];
        var expressionKinds = new short[scheduleCount];
        var misfires = new short[scheduleCount];
        var nextRuns = new DateTime?[scheduleCount];
        var descriptions = new string?[scheduleCount];
        var anchors = new DateTime?[scheduleCount];
        var fingerprints = new string[scheduleCount];
        var maxOutstandings = new int[scheduleCount];
        var fullBehaviors = new short[scheduleCount];
        var expireAfters = new int?[scheduleCount];
        var expireActions = new short?[scheduleCount];
        var availabilityNames = new string?[scheduleCount];
        var startAts = new DateTime?[scheduleCount];
        var endBefores = new DateTime?[scheduleCount];
        var scheduleIndex = 0;
        foreach (var definition in definitions)
        {
            foreach (var schedule in definition.Schedules)
            {
                scheduleDefinitionIds[scheduleIndex] = definition.DefinitionId;
                scheduleNames[scheduleIndex] = schedule.ScheduleName;
                expressions[scheduleIndex] = schedule.Expression;
                timeZones[scheduleIndex] = string.IsNullOrWhiteSpace(schedule.TimeZoneId) ? "UTC" : schedule.TimeZoneId;
                expressionKinds[scheduleIndex] = (short)schedule.ExpressionKind;
                misfires[scheduleIndex] = (short)schedule.MisfireStrategy;
                nextRuns[scheduleIndex] = schedule.NextOccurrenceAtUtc;
                descriptions[scheduleIndex] = schedule.Description;
                anchors[scheduleIndex] = schedule.IntervalAnchorAtUtc;
                fingerprints[scheduleIndex] = schedule.TimingFingerprint;
                maxOutstandings[scheduleIndex] = schedule.MaxOutstanding;
                fullBehaviors[scheduleIndex] = (short)schedule.FullBehavior;
                expireAfters[scheduleIndex] = schedule.ExpireAfterSeconds;
                expireActions[scheduleIndex] = (short?)schedule.ExpireAction;
                availabilityNames[scheduleIndex] = schedule.AvailabilityCalendarName;
                startAts[scheduleIndex] = schedule.StartAtUtc;
                endBefores[scheduleIndex] = schedule.EndBeforeUtc;
                scheduleIndex++;
            }
        }

        AddArray(postgres, "@p_d_job_ref", NpgsqlDbType.Uuid, jobRefs);
        AddArray(postgres, "@p_d_definition_id", NpgsqlDbType.Integer, definitionIds);
        AddArray(postgres, "@p_d_input_format_id", NpgsqlDbType.Smallint, inputFormatIds);
        AddArray(postgres, "@p_d_input", NpgsqlDbType.Bytea, inputs);
        AddArray(postgres, "@p_d_scheduled_delivery_code", NpgsqlDbType.Smallint, scheduledDeliveries);
        AddArray(postgres, "@p_s_definition_id", NpgsqlDbType.Integer, scheduleDefinitionIds);
        AddArray(postgres, "@p_s_schedule_name", NpgsqlDbType.Varchar, scheduleNames);
        AddArray(postgres, "@p_s_expression", NpgsqlDbType.Varchar, expressions);
        AddArray(postgres, "@p_s_time_zone", NpgsqlDbType.Varchar, timeZones);
        AddArray(postgres, "@p_s_expression_kind", NpgsqlDbType.Smallint, expressionKinds);
        AddArray(postgres, "@p_s_misfire", NpgsqlDbType.Smallint, misfires);
        AddArray(postgres, "@p_s_next_occurrence_at_utc", NpgsqlDbType.TimestampTz, nextRuns);
        AddArray(postgres, "@p_s_description", NpgsqlDbType.Varchar, descriptions);
        AddArray(postgres, "@p_s_interval_anchor_at_utc", NpgsqlDbType.TimestampTz, anchors);
        AddArray(postgres, "@p_s_timing_fingerprint", NpgsqlDbType.Varchar, fingerprints);
        AddArray(postgres, "@p_s_max_outstanding", NpgsqlDbType.Integer, maxOutstandings);
        AddArray(postgres, "@p_s_full_behavior_code", NpgsqlDbType.Smallint, fullBehaviors);
        AddArray(postgres, "@p_s_expire_after_seconds", NpgsqlDbType.Integer, expireAfters);
        AddArray(postgres, "@p_s_expire_action_code", NpgsqlDbType.Smallint, expireActions);
        AddArray(postgres, "@p_s_availability_calendar_name", NpgsqlDbType.Varchar, availabilityNames);
        AddArray(postgres, "@p_s_start_at_utc", NpgsqlDbType.TimestampTz, startAts);
        AddArray(postgres, "@p_s_end_before_utc", NpgsqlDbType.TimestampTz, endBefores);
    }

    public void BindPublishCalendar(DbCommand command, IReadOnlyList<PublishCalendarValues> rows) =>
        AddScalar((NpgsqlCommand)command, "@p_rows", NpgsqlDbType.Text, PublishCalendarJson.Rows(rows, static (writer, name, value) =>
            {
                if (value is { } instant)
                {
                    writer.WriteString(name, DbParams.ToUtc(instant).ToString("O", CultureInfo.InvariantCulture));
                }
                else
                {
                    writer.WriteNull(name);
                }
            }));

    public void BindAdmitScheduleFirings(DbCommand command, AdmitScheduleFiringsCommand request)
    {
        var postgres = (NpgsqlCommand)command;
        AddScalar(postgres, "@p_groups", NpgsqlDbType.Text, AdmitScheduleFiringsJson.Groups(request));
        AddScalar(postgres, "@p_rows", NpgsqlDbType.Text, AdmitScheduleFiringsJson.Rows(request, static (writer, name, value) =>
            {
                if (value is { } instant)
                {
                    writer.WriteString(name, DbParams.ToUtc(instant).ToString("O", CultureInfo.InvariantCulture));
                }
                else
                {
                    writer.WriteNull(name);
                }
            }));
    }

    public void BindCompleteExecutions(DbCommand command, CompleteExecutionsCommand request, string schema)
    {
        var postgres = (NpgsqlCommand)command;
        var completions = request.Completions;

        // PostgreSQL routine arguments are positional; this order matches complete_executions.
        AddArray(postgres, "@p_job_ids", NpgsqlDbType.Bigint, completions.Select(c => c.JobId).ToArray());
        AddArray(postgres, "@p_execution_numbers", NpgsqlDbType.Bigint, completions.Select(c => c.ExecutionNumber).ToArray());
        AddArray(postgres, "@p_succeeded", NpgsqlDbType.Boolean, completions.Select(c => c.Succeeded).ToArray());
        AddArray(postgres, "@p_result_format_ids", NpgsqlDbType.Smallint, completions.Select(c => (short)c.ResultFormatId).ToArray());
        AddArray(
            postgres,
            "@p_results",
            NpgsqlDbType.Bytea,
            completions.Select(c => c.ResultFormatId == JobPayloadFormat.None.Id ? null : c.Result.ToArray()).ToArray()
        );
        AddArray(postgres, "@p_event_codes", NpgsqlDbType.Smallint, completions.Select(c => (short)c.EventCode).ToArray());
        AddArray(postgres, "@p_reasons", NpgsqlDbType.Varchar, completions.Select(c => c.Reason).ToArray());
        AddArray(postgres, "@p_event_messages", NpgsqlDbType.Varchar, completions.Select(c => c.EventMessage).ToArray());
        AddArray(postgres, "@p_duration_ms", NpgsqlDbType.Integer, completions.Select(c => c.DurationMs).ToArray());
        AddArray(postgres, "@p_wait_ms", NpgsqlDbType.Integer, completions.Select(c => c.WaitMs).ToArray());
        AddArray(postgres, "@p_failure_counts", NpgsqlDbType.Integer, completions.Select(c => c.FailureCount).ToArray());
        AddArray(postgres, "@p_retention_seconds", NpgsqlDbType.Integer, completions.Select(c => c.RetentionSeconds).ToArray());
        AddArray(
            postgres,
            "@p_reschedule_event_codes",
            NpgsqlDbType.Smallint,
            completions.Select(c => (short?)c.RescheduleEventCode).ToArray()
        );
        AddArray(
            postgres,
            "@p_reschedule_delay_seconds",
            NpgsqlDbType.Integer,
            completions.Select(c => c.RescheduleDelaySeconds).ToArray()
        );
        AddArray(
            postgres,
            "@p_reschedule_resume_at_utc",
            NpgsqlDbType.TimestampTz,
            completions.Select(c => c.RescheduleResumeAtUtc).ToArray()
        );
        AddArray(postgres, "@p_wait_signal_names", NpgsqlDbType.Varchar, completions.Select(c => c.WaitSignalName).ToArray());
        AddArray(
            postgres,
            "@p_handler_job_status_codes",
            NpgsqlDbType.Smallint,
            completions.Select(c => (short?)c.HandlerStatusCode).ToArray()
        );
        AddArray(postgres, "@p_final_job_status_codes", NpgsqlDbType.Smallint, completions.Select(c => (short?)c.FinalStatus).ToArray());
        AddArray(postgres, "@p_job_next_run_at_utc", NpgsqlDbType.TimestampTz, completions.Select(c => c.JobNextRunAtUtc).ToArray());
        AddArray(postgres, "@p_has_schedule", NpgsqlDbType.Boolean, completions.Select(c => c.HasSchedule).ToArray());

        AddScalar(postgres, "@p_plain", NpgsqlDbType.Boolean, completions.All(c => c.IsPlain));
        AddScalar(postgres, "@p_schedule_lock_key", NpgsqlDbType.Integer, AdvisoryLockKey.Schedules(schema));
    }

    /// <summary>Npgsql parameter primitives the dialect's own binders use to shape command parameters.</summary>
    private static void AddScalar(NpgsqlCommand command, string name, NpgsqlDbType type, object value) =>
        command.Parameters.Add(
            new NpgsqlParameter
            {
                ParameterName = name,
                NpgsqlDbType = type,
                Value = value,
            }
        );

    private static void AddArray(NpgsqlCommand command, string name, NpgsqlDbType elementType, object value) =>
        command.Parameters.Add(
            new NpgsqlParameter
            {
                ParameterName = name,
                NpgsqlDbType = NpgsqlDbType.Array | elementType,
                Value = value,
            }
        );
}
