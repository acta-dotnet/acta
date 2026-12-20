SET NOCOUNT ON;
SET XACT_ABORT ON;

/* Runs in the caller's transaction. */
/* GetScheduleUpsertTarget already holds the namespace's schedule lock exclusive. */
DECLARE @now DATETIME2(7) = SYSUTCDATETIME();
DECLARE @tenant_id INT = NULL;
DECLARE @slot_id BIGINT = NULL;
DECLARE @schedule_id INT = @p_existing_schedule_id;
DECLARE @action SMALLINT = 1 /* ControlAction.Applied */;

-- Resolve an existing Active tenant when named; unknown or suspended tenants are rejected without creating rows.
IF @p_tenant_name IS NOT NULL
    BEGIN
        SELECT @tenant_id = t.tenant_id
        FROM {{schema}}.tenants t WITH (HOLDLOCK, FORCESEEK (ux_tenants_name (tenant_name)))
        WHERE t.tenant_name = @p_tenant_name AND t.tenant_status_code = 10 /* TenantStatus.Active */;

        IF @tenant_id IS NULL
            BEGIN
                SELECT
                    CAST(3 /* ControlAction.Rejected */ AS SMALLINT) AS action,
                    CAST(NULL AS TINYINT) AS status,
                    CAST(NULL AS DATETIME2(7)) AS paused_until_utc,
                    CAST(NULL AS DATETIME2(7)) AS next_occurrence_at_utc,
                    CAST(NULL AS BIGINT) AS version;
                RETURN;
            END;
    END;

IF @schedule_id IS NOT NULL
    BEGIN
        DECLARE @changed BIT = 0;
        IF @p_retime = 1 OR @p_wake_parked = 1
            SET @changed = 1;
        ELSE IF EXISTS (
            SELECT 1
            FROM {{schema}}.schedules s WITH (FORCESEEK)
            WHERE
                s.schedule_id = @schedule_id
                AND s.schedule_origin_code = 20 /* ScheduleOrigin.Dynamic */
                AND (
                    DATALENGTH(s.input) <> DATALENGTH(@p_input)
                    OR (
                        s.description IS NOT NULL
                        AND @p_description IS NOT NULL
                        AND (
                            DATALENGTH(s.description) <> DATALENGTH(@p_description)
                            OR s.description COLLATE Latin1_General_100_BIN2 <> @p_description COLLATE Latin1_General_100_BIN2
                        )
                    )
                    OR EXISTS (
                        SELECT
                            s.expression, s.time_zone_id, s.expression_kind_code, s.misfire_strategy_code,
                            s.interval_anchor_at_utc, s.timing_fingerprint, s.max_outstanding, s.full_behavior_code,
                            s.expire_after_seconds, s.expire_action_code, s.availability_calendar_name,
                            s.start_at_utc, s.end_before_utc, s.tenant_id, s.input_format_id, s.input, s.description
                        EXCEPT
                        SELECT
                            @p_expression, @p_time_zone_id, @p_expression_kind_code, @p_misfire_strategy_code,
                            @p_interval_anchor_at_utc, @p_timing_fingerprint, @p_max_outstanding, @p_full_behavior_code,
                            @p_expire_after_seconds, @p_expire_action_code, @p_availability_calendar_name,
                            @p_start_at_utc, @p_end_before_utc, @tenant_id, @p_input_format_id, @p_input, @p_description
                    )
                )
        )
            SET @changed = 1;

        IF @changed = 0
            SET @action = 6 /* ControlAction.AlreadyInState */;
    END;

IF @action = 1 /* ControlAction.Applied */
    BEGIN
        -- Permanent delivery ensures the definition's permanent slot job exists (Idle) without altering an existing
        -- slot.
        IF @p_scheduled_delivery_code = 10 /* ScheduledDelivery.Permanent */
            BEGIN
                SELECT @slot_id = j.job_id
                FROM {{schema}}.jobs j WITH (INDEX (ux_jobs_slot), FORCESEEK)
                WHERE j.definition_id = @p_definition_id AND j.job_kind_code = 20 /* JobKind.Permanent */;

                IF @slot_id IS NULL
                    BEGIN
                        -- Drawn as the column's default draws it (docs/sql-internals.md, "Job and event ids"): SCOPE_IDENTITY sees no sequence.
                        SET @slot_id = (@@SPID & 63) * CAST(100000000000000 AS BIGINT) + NEXT VALUE FOR {{schema}}.jobs_job_id_seq;
                        INSERT INTO {{schema}}.jobs (
                            job_id, job_kind_code, job_ref, lineage_root_job_id, parent_job_id, correlation_key,
                            namespace_id, definition_id,
                            input_format_id, input,
                            concurrency_key, event_recording_code,
                            created_at_utc
                        )
                        SELECT
                            @slot_id, 20 /* JobKind.Permanent */, @p_slot_job_ref, NULL, NULL, NULL,
                            @p_namespace_id, jd.definition_id,
                            jd.default_input_format_id, jd.default_input,
                            NULL, jd.event_recording_code_effective,
                            @now
                        FROM {{schema}}.definitions jd WITH (FORCESEEK)
                        WHERE jd.definition_id = @p_definition_id;

                        INSERT INTO {{schema}}.jobs_state (
                            job_id, namespace_id, job_status_code, job_priority_code, next_run_at_utc,
                            execution_number, failure_count, retention_until_utc,
                            modified_at_utc, version
                        )
                        SELECT
                            @slot_id, @p_namespace_id, 40 /* JobStatus.Idle */, jd.job_priority_code_effective, NULL,
                            0, 0, NULL,
                            @now, 0
                        FROM {{schema}}.definitions jd WITH (FORCESEEK)
                        WHERE jd.definition_id = @p_definition_id;
                    END;
            END;

        -- Insert path: create a new Dynamic schedule row and its initial schedules_state cursor.
        IF @schedule_id IS NULL
            BEGIN
                INSERT INTO {{schema}}.schedules (
                    namespace_id, job_id, definition_id, schedule_name, schedule_origin_code,
                    expression, time_zone_id, expression_kind_code, misfire_strategy_code,
                    interval_anchor_at_utc, timing_fingerprint,
                    max_outstanding, full_behavior_code, expire_after_seconds, expire_action_code,
                    availability_calendar_name, start_at_utc, end_before_utc,
                    tenant_id, input_format_id, input,
                    schedule_status_code, paused_until_utc, description,
                    created_at_utc, modified_at_utc, version
                )
                VALUES (
                    @p_namespace_id, @slot_id, @p_definition_id, @p_schedule_name, 20 /* ScheduleOrigin.Dynamic */,
                    @p_expression, @p_time_zone_id, @p_expression_kind_code, @p_misfire_strategy_code,
                    @p_interval_anchor_at_utc, @p_timing_fingerprint,
                    @p_max_outstanding, @p_full_behavior_code, @p_expire_after_seconds, @p_expire_action_code,
                    @p_availability_calendar_name, @p_start_at_utc, @p_end_before_utc,
                    @tenant_id, @p_input_format_id, @p_input,
                    10 /* ScheduleStatus.Active */, NULL, @p_description,
                    @now, @now, 0
                );
                SET @schedule_id = CAST(SCOPE_IDENTITY() AS INT);

                INSERT INTO {{schema}}.schedules_state (
                    schedule_id, namespace_id,
                    next_occurrence_at_utc, next_evaluation_at_utc, evaluation_status_code, outstanding_count,
                    version, modified_at_utc
                )
                VALUES (
                    @schedule_id, @p_namespace_id,
                    @p_next_occurrence_at_utc, @p_next_occurrence_at_utc,
                    CASE WHEN @p_next_occurrence_at_utc IS NULL THEN 30 /* ScheduleEvaluationStatus.Exhausted */ ELSE 10 /* ScheduleEvaluationStatus.Scheduled */ END,
                    0,
                    0, @now
                );
            END
        ELSE
            BEGIN
                -- Update path: retime schedules_state (and record schedule.retimed) when timing changed, or wake parked state
                -- when capacity/expiry changed, preserving Paused/paused_until_utc/pause_message on the config row.
                IF @p_retime = 1
                    BEGIN
                        INSERT INTO {{schema}}.events (
                            event_code, created_at_utc, namespace_id,
                            entity_code, entity_id,
                            definition_id, tenant_id, lineage_root_job_id,
                            execution_number,
                            actor, details_format_id, details
                        )
                        SELECT
                            40 /* EventCode.ScheduleRetimed */, @now, @p_namespace_id,
                            CASE WHEN s.job_id IS NULL THEN 3 /* EntityKind.Definition */ ELSE 4 /* EntityKind.Job */ END,
                            COALESCE(s.job_id, s.definition_id),
                            s.definition_id, @tenant_id, COALESCE(j.lineage_root_job_id, j.job_id),
                            r.execution_number,
                            @p_actor, 1 /* JobPayloadFormat.Json */, @p_retimed_details
                        FROM {{schema}}.schedules s WITH (FORCESEEK)
                        LEFT JOIN {{schema}}.jobs j WITH (FORCESEEK) ON j.job_id = s.job_id
                        LEFT JOIN {{schema}}.jobs_state r WITH (FORCESEEK) ON r.job_id = s.job_id
                        WHERE s.schedule_id = @schedule_id;

                        UPDATE st
                        SET
                            next_occurrence_at_utc = @p_next_occurrence_at_utc,
                            next_evaluation_at_utc = CASE WHEN s.schedule_status_code = 30 /* ScheduleStatus.Paused */ THEN s.paused_until_utc ELSE @p_next_occurrence_at_utc END,
                            evaluation_status_code = CASE WHEN @p_next_occurrence_at_utc IS NULL THEN 30 /* ScheduleEvaluationStatus.Exhausted */ ELSE 10 /* ScheduleEvaluationStatus.Scheduled */ END,
                            version = st.version + 1,
                            modified_at_utc = @now
                        FROM {{schema}}.schedules_state st WITH (FORCESEEK)
                        INNER JOIN {{schema}}.schedules s WITH (FORCESEEK) ON s.schedule_id = st.schedule_id
                        WHERE st.schedule_id = @schedule_id;
                    END
                ELSE IF @p_wake_parked = 1
                    BEGIN
                        UPDATE st
                        SET
                            next_evaluation_at_utc = @now,
                            evaluation_status_code = 10 /* ScheduleEvaluationStatus.Scheduled */,
                            version = st.version + 1,
                            modified_at_utc = @now
                        FROM {{schema}}.schedules_state st WITH (FORCESEEK)
                        WHERE st.schedule_id = @schedule_id;
                    END
                ELSE
                    BEGIN
                        -- Reassigning a tenant-parked schedule to an Active tenant (or tenantless) without retiming restores its due
                        -- cursor as the tenant's resume would: a paused schedule at its pause end, one that waits for capacity or its job or
                        -- was resumed at once, any other at its next occurrence.
                        UPDATE st
                        SET
                            next_evaluation_at_utc = CASE
                                WHEN s.schedule_status_code = 30 /* ScheduleStatus.Paused */ THEN s.paused_until_utc
                                WHEN st.evaluation_status_code IN (
                                    20 /* ScheduleEvaluationStatus.WaitingForCapacity */,
                                    50 /* ScheduleEvaluationStatus.JobUnavailable */,
                                    60 /* ScheduleEvaluationStatus.Resumed */
                                )
                                    THEN @now
                                ELSE st.next_occurrence_at_utc
                            END,
                            version = st.version + 1,
                            modified_at_utc = @now
                        FROM {{schema}}.schedules_state st WITH (FORCESEEK)
                        INNER JOIN {{schema}}.schedules s WITH (FORCESEEK) ON s.schedule_id = st.schedule_id
                        WHERE
                            st.schedule_id = @schedule_id
                            AND st.next_evaluation_at_utc IS NULL
                            AND (
                                (s.schedule_status_code = 30 /* ScheduleStatus.Paused */ AND s.paused_until_utc IS NOT NULL)
                                OR (
                                    s.schedule_status_code = 10 /* ScheduleStatus.Active */
                                    AND st.next_occurrence_at_utc IS NOT NULL
                                    AND st.evaluation_status_code <> 30 /* ScheduleEvaluationStatus.Exhausted */
                                )
                            );
                    END;

                UPDATE s
                SET
                    expression = @p_expression,
                    time_zone_id = @p_time_zone_id,
                    expression_kind_code = @p_expression_kind_code,
                    misfire_strategy_code = @p_misfire_strategy_code,
                    interval_anchor_at_utc = @p_interval_anchor_at_utc,
                    timing_fingerprint = @p_timing_fingerprint,
                    max_outstanding = @p_max_outstanding,
                    full_behavior_code = @p_full_behavior_code,
                    expire_after_seconds = @p_expire_after_seconds,
                    expire_action_code = @p_expire_action_code,
                    availability_calendar_name = @p_availability_calendar_name,
                    start_at_utc = @p_start_at_utc,
                    end_before_utc = @p_end_before_utc,
                    tenant_id = @tenant_id,
                    input_format_id = @p_input_format_id,
                    input = @p_input,
                    description = @p_description,
                    modified_at_utc = @now,
                    version = s.version + 1
                FROM {{schema}}.schedules s WITH (FORCESEEK)
                WHERE s.schedule_id = @schedule_id AND s.schedule_origin_code = 20 /* ScheduleOrigin.Dynamic */;
            END;

        INSERT INTO {{schema}}.events (
            event_code, created_at_utc, namespace_id,
            entity_code, entity_id,
            definition_id, tenant_id, lineage_root_job_id,
            execution_number,
            event_message, actor, details_format_id, details
        )
        SELECT
            43 /* EventCode.ScheduleUpserted */, @now, @p_namespace_id,
            CASE WHEN s.job_id IS NULL THEN 3 /* EntityKind.Definition */ ELSE 4 /* EntityKind.Job */ END,
            COALESCE(s.job_id, s.definition_id),
            s.definition_id, s.tenant_id, COALESCE(j.lineage_root_job_id, j.job_id),
            r.execution_number,
            @p_event_message, @p_actor, @p_details_format_id, @p_details
        FROM {{schema}}.schedules s WITH (FORCESEEK)
        LEFT JOIN {{schema}}.jobs j WITH (FORCESEEK) ON j.job_id = s.job_id
        LEFT JOIN {{schema}}.jobs_state r WITH (FORCESEEK) ON r.job_id = s.job_id
        WHERE s.schedule_id = @schedule_id;
    END;

SELECT
    @action AS action,
    s.schedule_status_code AS status,
    s.paused_until_utc,
    st.next_occurrence_at_utc,
    s.version AS version
FROM {{schema}}.schedules s WITH (FORCESEEK)
INNER JOIN {{schema}}.schedules_state st WITH (FORCESEEK) ON st.schedule_id = s.schedule_id
WHERE s.schedule_id = @schedule_id;
