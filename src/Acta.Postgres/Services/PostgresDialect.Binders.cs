using System.Data.Common;
using System.Globalization;
using Npgsql;
using NpgsqlTypes;

namespace Acta.Postgres;

internal sealed partial class PostgresDialect
{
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
        var execCount = executions.Count;
        long[] jobIds;
        long[] executionNumbers;
        if (execCount == 0)
        {
            jobIds = [];
            executionNumbers = [];
        }
        else
        {
            jobIds = new long[execCount];
            executionNumbers = new long[execCount];
            for (var i = 0; i < execCount; i++)
            {
                var execution = executions[i];
                jobIds[i] = execution.JobId;
                executionNumbers[i] = execution.ExecutionNumber;
            }
        }

        var lockCount = locks.Count;
        short[] lockKindCodes;
        string[] lockKeys;
        long[] lockSlots;
        Guid[] holdTokens;
        if (lockCount == 0)
        {
            lockKindCodes = [];
            lockKeys = [];
            lockSlots = [];
            holdTokens = [];
        }
        else
        {
            lockKindCodes = new short[lockCount];
            lockKeys = new string[lockCount];
            lockSlots = new long[lockCount];
            holdTokens = new Guid[lockCount];
            for (var i = 0; i < lockCount; i++)
            {
                var hold = locks[i];
                lockKindCodes[i] = (short)hold.Kind;
                lockKeys[i] = hold.Key;
                lockSlots[i] = hold.Slot;
                holdTokens[i] = hold.HoldToken;
            }
        }

        AddArray(postgres, "@p_job_ids", NpgsqlDbType.Bigint, jobIds);
        AddArray(postgres, "@p_execution_numbers", NpgsqlDbType.Bigint, executionNumbers);
        AddArray(postgres, "@p_lock_kind_codes", NpgsqlDbType.Smallint, lockKindCodes);
        AddArray(postgres, "@p_lock_keys", NpgsqlDbType.Varchar, lockKeys);
        AddArray(postgres, "@p_lock_slots", NpgsqlDbType.Bigint, lockSlots);
        AddArray(postgres, "@p_hold_tokens", NpgsqlDbType.Uuid, holdTokens);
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
        var laneNames = new string?[count];
        var tagCount = 0;
        var plain = true;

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
            inputs[i] = row.Input.Format.IsNone ? null : DbParams.OwnedBytes(row.Input.Data);
            concurrencyKeys[i] = row.ConcurrencyKey;
            nextRunAtUtcs[i] = row.NextRunAtUtc is { } nextRun ? DbParams.ToUtc(nextRun) : null;
            delaySeconds[i] = row.DelaySeconds;
            parentIds[i] = row.ParentJobId;
            tenantNames[i] = row.TenantName;
            tenantOverrides[i] = row.OverrideParentTenant;
            laneNames[i] = row.Lane;
            if (row.Tags is { Count: > 0 } rowTags)
            {
                tagCount += rowTags.Count;
                plain = false;
            }
            if (row.ParentJobId is not null || row.IdempotencyKey is not null || row.TenantName is not null || row.Lane is not null)
            {
                plain = false;
            }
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

        int[] tagOrdinals;
        string[] tagNames;
        string?[] tagValues;
        string?[] tagValueSearches;
        if (tagCount == 0)
        {
            tagOrdinals = [];
            tagNames = [];
            tagValues = [];
            tagValueSearches = [];
        }
        else
        {
            tagOrdinals = new int[tagCount];
            tagNames = new string[tagCount];
            tagValues = new string?[tagCount];
            tagValueSearches = new string?[tagCount];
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
        }

        AddArray(postgres, "@p_tag_ordinal", NpgsqlDbType.Integer, tagOrdinals);
        AddArray(postgres, "@p_tag_name", NpgsqlDbType.Varchar, tagNames);
        AddArray(postgres, "@p_tag_value", NpgsqlDbType.Varchar, tagValues);
        AddArray(postgres, "@p_tag_value_search", NpgsqlDbType.Varchar, tagValueSearches);
        AddArray(postgres, "@p_b_lane_name", NpgsqlDbType.Varchar, laneNames);
        AddScalar(postgres, "@p_plain", NpgsqlDbType.Boolean, plain);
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
        AddScalar(postgres, "@p_input", NpgsqlDbType.Bytea, row.Input.Format.IsNone ? DBNull.Value : DbParams.OwnedBytes(row.Input.Data));
        AddScalar(postgres, "@p_concurrency_key", NpgsqlDbType.Varchar, (object?)row.ConcurrencyKey ?? DBNull.Value);
        AddScalar(
            postgres,
            "@p_next_run_at_utc",
            NpgsqlDbType.TimestampTz,
            row.NextRunAtUtc is { } nextRun ? DbParams.ToUtc(nextRun) : DBNull.Value
        );
        AddScalar(postgres, "@p_delay_seconds", NpgsqlDbType.Integer, row.DelaySeconds is { } delaySeconds ? delaySeconds : DBNull.Value);
        AddScalar(postgres, "@p_parent_job_id", NpgsqlDbType.Bigint, row.ParentJobId is { } parentJobId ? parentJobId : DBNull.Value);
        AddScalar(postgres, "@p_tenant_name", NpgsqlDbType.Varchar, (object?)row.TenantName ?? DBNull.Value);
        AddScalar(postgres, "@p_tenant_override", NpgsqlDbType.Boolean, row.OverrideParentTenant);

        var tagCount = row.Tags?.Count ?? 0;
        string[] tagNames;
        string?[] tagValues;
        string?[] tagValueSearches;
        if (tagCount == 0)
        {
            tagNames = [];
            tagValues = [];
            tagValueSearches = [];
        }
        else
        {
            tagNames = new string[tagCount];
            tagValues = new string?[tagCount];
            tagValueSearches = new string?[tagCount];
            for (var i = 0; i < tagCount; i++)
            {
                tagNames[i] = row.Tags![i].Name;
                tagValues[i] = row.Tags[i].Value;
                tagValueSearches[i] = TagValueSearch.Normalize(row.Tags[i].Value);
            }
        }

        AddArray(postgres, "@p_tag_name", NpgsqlDbType.Varchar, tagNames);
        AddArray(postgres, "@p_tag_value", NpgsqlDbType.Varchar, tagValues);
        AddArray(postgres, "@p_tag_value_search", NpgsqlDbType.Varchar, tagValueSearches);
        AddScalar(postgres, "@p_lane_name", NpgsqlDbType.Varchar, (object?)row.Lane ?? DBNull.Value);
    }

    public void BindRegisterDefinitions(DbCommand command, int namespaceId, IReadOnlyList<DefinitionValues> rows, string schema)
    {
        var postgres = (NpgsqlCommand)command;
        AddScalar(postgres, "@p_namespace_id", NpgsqlDbType.Integer, namespaceId);
        AddColumn(postgres, "@p_d_definition_name", NpgsqlDbType.Varchar, rows, row => row.DefinitionName);
        AddColumn(postgres, "@p_d_job_priority_code", NpgsqlDbType.Smallint, rows, row => (short)row.JobPriorityCode);
        AddColumn(postgres, "@p_d_max_attempts", NpgsqlDbType.Integer, rows, row => row.MaxAttempts);
        AddColumn(postgres, "@p_d_concurrency_limit", NpgsqlDbType.Integer, rows, row => row.ConcurrencyLimit);
        AddColumn(postgres, "@p_d_rate_limit", NpgsqlDbType.Varchar, rows, row => row.RateLimit);
        AddColumn(postgres, "@p_d_rate_name", NpgsqlDbType.Varchar, rows, row => row.RateName);
        AddColumn(postgres, "@p_d_backoff", NpgsqlDbType.Varchar, rows, row => row.Backoff);
        AddColumn(postgres, "@p_d_execution_timeout", NpgsqlDbType.Integer, rows, row => row.ExecutionTimeoutSeconds);
        AddColumn(postgres, "@p_d_deadline_seconds", NpgsqlDbType.Integer, rows, row => row.DeadlineSeconds);
        AddColumn(postgres, "@p_d_deadline_behavior", NpgsqlDbType.Smallint, rows, row => (short)row.DeadlineBehaviorCode);
        AddColumn(postgres, "@p_d_job_retention", NpgsqlDbType.Integer, rows, row => row.JobRetentionSeconds);
        AddColumn(postgres, "@p_d_input_type_name", NpgsqlDbType.Varchar, rows, row => row.InputTypeName);
        AddColumn(postgres, "@p_d_result_type_name", NpgsqlDbType.Varchar, rows, row => row.ResultTypeName);
        AddColumn(postgres, "@p_d_input_format_id", NpgsqlDbType.Smallint, rows, row => (short)row.InputFormatId);
        AddColumn(postgres, "@p_d_input_format_name", NpgsqlDbType.Varchar, rows, row => row.InputFormatName);
        AddColumn(postgres, "@p_d_result_format_id", NpgsqlDbType.Smallint, rows, row => (short)row.ResultFormatId);
        AddColumn(postgres, "@p_d_result_format_name", NpgsqlDbType.Varchar, rows, row => row.ResultFormatName);
        AddColumn(postgres, "@p_d_event_recording_code", NpgsqlDbType.Smallint, rows, row => (short)row.EventRecordingCode);
        AddColumn(postgres, "@p_d_alert_profile_code", NpgsqlDbType.Smallint, rows, row => (short)row.AlertProfileCode);
        AddColumn(postgres, "@p_d_firing_failure_policy_code", NpgsqlDbType.Smallint, rows, row => (short)row.FiringFailurePolicyCode);
        AddColumn(postgres, "@p_d_scheduled_delivery_code", NpgsqlDbType.Smallint, rows, row => (short)row.ScheduledDeliveryCode);
        AddColumn(postgres, "@p_d_default_input_format_id", NpgsqlDbType.Smallint, rows, row => (short)row.DefaultInputFormatId);
        AddColumn(postgres, "@p_d_default_input", NpgsqlDbType.Bytea, rows, row =>
            row.DefaultInputFormatId == 0 ? null : row.DefaultInput.ToArray()
        );
        AddColumn(postgres, "@p_d_tenant_requirement", NpgsqlDbType.Smallint, rows, row => (short)row.TenantRequirementCode);
        AddColumn(postgres, "@p_d_alert_channel_name", NpgsqlDbType.Varchar, rows, row => row.AlertChannelName);
        AddColumn(postgres, "@p_d_runbook_url", NpgsqlDbType.Varchar, rows, row => row.RunbookUrl);
        AddColumn(postgres, "@p_d_display_name", NpgsqlDbType.Varchar, rows, row => row.DisplayName);
        AddColumn(postgres, "@p_d_description", NpgsqlDbType.Varchar, rows, row => row.Description);
        AddColumn(postgres, "@p_d_definition_hash", NpgsqlDbType.Varchar, rows, row => row.DefinitionHash);
        AddColumn(postgres, "@p_d_lane_name", NpgsqlDbType.Varchar, rows, row => row.LaneName);
        AddColumn(postgres, "@p_d_manifest", NpgsqlDbType.Text, rows, row => row.Manifest);
        AddColumn(postgres, "@p_d_input_template_json", NpgsqlDbType.Text, rows, row => row.InputTemplateJson);
    }

    public void BindRegisterSchedules(
        DbCommand command,
        IReadOnlyList<DefinitionSchedules> definitions,
        IReadOnlyList<Guid> slotRefs,
        string schema
    )
    {
        var postgres = (NpgsqlCommand)command;
        var schedules = definitions.SelectMany(d => d.Schedules, (d, s) => (d.DefinitionId, Schedule: s)).ToList();
        AddArray(postgres, "@p_d_job_ref", NpgsqlDbType.Uuid, definitions.Select((_, i) => slotRefs[i]).ToArray());
        AddColumn(postgres, "@p_d_definition_id", NpgsqlDbType.Integer, definitions, d => d.DefinitionId);
        AddColumn(postgres, "@p_d_input_format_id", NpgsqlDbType.Smallint, definitions, d => (short)d.InputFormatId);
        AddColumn(postgres, "@p_d_input", NpgsqlDbType.Bytea, definitions, d =>
            d.InputFormatId == JobPayloadFormat.None.Id ? null : d.Input.ToArray()
        );
        AddColumn(postgres, "@p_d_scheduled_delivery_code", NpgsqlDbType.Smallint, definitions, d => (short)d.ScheduledDelivery);
        AddColumn(postgres, "@p_s_definition_id", NpgsqlDbType.Integer, schedules, s => s.DefinitionId);
        AddColumn(postgres, "@p_s_schedule_name", NpgsqlDbType.Varchar, schedules, s => s.Schedule.ScheduleName);
        AddColumn(postgres, "@p_s_expression", NpgsqlDbType.Varchar, schedules, s => s.Schedule.Expression);
        AddColumn(postgres, "@p_s_time_zone", NpgsqlDbType.Varchar, schedules, s =>
            string.IsNullOrWhiteSpace(s.Schedule.TimeZoneId) ? "UTC" : s.Schedule.TimeZoneId
        );
        AddColumn(postgres, "@p_s_expression_kind", NpgsqlDbType.Smallint, schedules, s => (short)s.Schedule.ExpressionKind);
        AddColumn(postgres, "@p_s_misfire", NpgsqlDbType.Smallint, schedules, s => (short)s.Schedule.MisfireStrategy);
        AddColumn(postgres, "@p_s_next_occurrence_at_utc", NpgsqlDbType.TimestampTz, schedules, s => s.Schedule.NextOccurrenceAtUtc);
        AddColumn(postgres, "@p_s_description", NpgsqlDbType.Varchar, schedules, s => s.Schedule.Description);
        AddColumn(postgres, "@p_s_interval_anchor_at_utc", NpgsqlDbType.TimestampTz, schedules, s => s.Schedule.IntervalAnchorAtUtc);
        AddColumn(postgres, "@p_s_timing_fingerprint", NpgsqlDbType.Varchar, schedules, s => s.Schedule.TimingFingerprint);
        AddColumn(postgres, "@p_s_max_outstanding", NpgsqlDbType.Integer, schedules, s => s.Schedule.MaxOutstanding);
        AddColumn(postgres, "@p_s_full_behavior_code", NpgsqlDbType.Smallint, schedules, s => (short)s.Schedule.FullBehavior);
        AddColumn(postgres, "@p_s_expire_after_seconds", NpgsqlDbType.Integer, schedules, s => s.Schedule.ExpireAfterSeconds);
        AddColumn(postgres, "@p_s_expire_action_code", NpgsqlDbType.Smallint, schedules, s => (short?)s.Schedule.ExpireAction);
        AddColumn(postgres, "@p_s_availability_calendar_name", NpgsqlDbType.Varchar, schedules, s => s.Schedule.AvailabilityCalendarName);
        AddColumn(postgres, "@p_s_start_at_utc", NpgsqlDbType.TimestampTz, schedules, s => s.Schedule.StartAtUtc);
        AddColumn(postgres, "@p_s_end_before_utc", NpgsqlDbType.TimestampTz, schedules, s => s.Schedule.EndBeforeUtc);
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
        var count = completions.Count;

        var jobIds = new long[count];
        var executionNumbers = new long[count];
        var succeeded = new bool[count];
        var resultFormatIds = new short[count];
        var results = new byte[]?[count];
        var eventCodes = new short[count];
        var reasons = new string?[count];
        var reasonFacts = new string?[count];
        var eventMessages = new string?[count];
        var durationMs = new int?[count];
        var waitMs = new int?[count];
        var failureCounts = new int?[count];
        var retentionSeconds = new int?[count];
        var rescheduleEventCodes = new short?[count];
        var rescheduleDelaySeconds = new int?[count];
        var rescheduleResumeAtUtcs = new DateTime?[count];
        var waitSignalNames = new string?[count];
        var handlerStatusCodes = new short?[count];
        var finalStatusCodes = new short?[count];
        var jobNextRunAtUtcs = new DateTime?[count];
        var hasSchedule = new bool[count];
        var definitionIds = new int[count];
        var tenantIds = new int?[count];
        var eventRecordingCodes = new short[count];
        var alertsEnabled = new bool[count];

        for (var i = 0; i < count; i++)
        {
            var c = completions[i];
            jobIds[i] = c.JobId;
            executionNumbers[i] = c.ExecutionNumber;
            succeeded[i] = c.Succeeded;
            resultFormatIds[i] = c.ResultFormatId;
            results[i] = c.ResultFormatId == JobPayloadFormat.None.Id ? null : DbParams.OwnedBytes(c.Result);
            eventCodes[i] = (short)c.EventCode;
            reasons[i] = c.Reason;
            reasonFacts[i] = c.ReasonFacts;
            eventMessages[i] = c.EventMessage;
            durationMs[i] = c.DurationMs;
            waitMs[i] = c.WaitMs;
            failureCounts[i] = c.FailureCount;
            retentionSeconds[i] = c.RetentionSeconds;
            rescheduleEventCodes[i] = c.RescheduleEventCode is { } rec ? (short)rec : null;
            rescheduleDelaySeconds[i] = c.RescheduleDelaySeconds;
            rescheduleResumeAtUtcs[i] = c.RescheduleResumeAtUtc;
            waitSignalNames[i] = c.WaitSignalName;
            handlerStatusCodes[i] = c.HandlerStatusCode is { } hsc ? (short)hsc : null;
            finalStatusCodes[i] = c.FinalStatus is { } fs ? (short)fs : null;
            jobNextRunAtUtcs[i] = c.JobNextRunAtUtc;
            hasSchedule[i] = c.HasSchedule;
            definitionIds[i] = c.DefinitionId;
            tenantIds[i] = c.TenantId;
            eventRecordingCodes[i] = (short)c.EventRecording;
            alertsEnabled[i] = c.AlertsEnabled;
        }

        // PostgreSQL routine arguments are positional; this order matches complete_executions.
        AddArray(postgres, "@p_job_ids", NpgsqlDbType.Bigint, jobIds);
        AddArray(postgres, "@p_execution_numbers", NpgsqlDbType.Bigint, executionNumbers);
        AddArray(postgres, "@p_succeeded", NpgsqlDbType.Boolean, succeeded);
        AddArray(postgres, "@p_result_format_ids", NpgsqlDbType.Smallint, resultFormatIds);
        AddArray(postgres, "@p_results", NpgsqlDbType.Bytea, results);
        AddArray(postgres, "@p_event_codes", NpgsqlDbType.Smallint, eventCodes);
        AddArray(postgres, "@p_reasons", NpgsqlDbType.Varchar, reasons);
        AddArray(postgres, "@p_reason_facts", NpgsqlDbType.Varchar, reasonFacts);
        AddArray(postgres, "@p_event_messages", NpgsqlDbType.Varchar, eventMessages);
        AddArray(postgres, "@p_duration_ms", NpgsqlDbType.Integer, durationMs);
        AddArray(postgres, "@p_wait_ms", NpgsqlDbType.Integer, waitMs);
        AddArray(postgres, "@p_failure_counts", NpgsqlDbType.Integer, failureCounts);
        AddArray(postgres, "@p_retention_seconds", NpgsqlDbType.Integer, retentionSeconds);
        AddArray(postgres, "@p_reschedule_event_codes", NpgsqlDbType.Smallint, rescheduleEventCodes);
        AddArray(postgres, "@p_reschedule_delay_seconds", NpgsqlDbType.Integer, rescheduleDelaySeconds);
        AddArray(postgres, "@p_reschedule_resume_at_utc", NpgsqlDbType.TimestampTz, rescheduleResumeAtUtcs);
        AddArray(postgres, "@p_wait_signal_names", NpgsqlDbType.Varchar, waitSignalNames);
        AddArray(postgres, "@p_handler_job_status_codes", NpgsqlDbType.Smallint, handlerStatusCodes);
        AddArray(postgres, "@p_final_job_status_codes", NpgsqlDbType.Smallint, finalStatusCodes);
        AddArray(postgres, "@p_job_next_run_at_utc", NpgsqlDbType.TimestampTz, jobNextRunAtUtcs);
        AddArray(postgres, "@p_has_schedule", NpgsqlDbType.Boolean, hasSchedule);
        AddArray(postgres, "@p_definition_ids", NpgsqlDbType.Integer, definitionIds);
        AddArray(postgres, "@p_tenant_ids", NpgsqlDbType.Integer, tenantIds);
        AddArray(postgres, "@p_event_recording_codes", NpgsqlDbType.Smallint, eventRecordingCodes);
        AddArray(postgres, "@p_alerts_enabled", NpgsqlDbType.Boolean, alertsEnabled);

        AddScalar(postgres, "@p_plain", NpgsqlDbType.Boolean, request.IsPlain);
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

    /// <summary>One column of <paramref name="rows"/> as an array parameter, for the deploy binders, which run cold.</summary>
    private static void AddColumn<TRow, TValue>(
        NpgsqlCommand command,
        string name,
        NpgsqlDbType elementType,
        IReadOnlyList<TRow> rows,
        Func<TRow, TValue> value
    ) => AddArray(command, name, elementType, rows.Select(value).ToArray());
}
