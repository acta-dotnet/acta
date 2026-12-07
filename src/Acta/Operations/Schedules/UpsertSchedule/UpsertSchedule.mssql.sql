SET NOCOUNT ON;
SET XACT_ABORT ON;

-- Runs in the caller's transaction (GetScheduleUpsertTarget already holds the namespace schedule lock exclusive).
DECLARE @now DATETIME2(7) = SYSUTCDATETIME();
DECLARE @tenant_id INT = NULL;
DECLARE @slot_id BIGINT = NULL;
DECLARE @schedule_id INT = @p_existing_schedule_id;

IF @p_tenant_name IS NOT NULL
    BEGIN
        SELECT @tenant_id = t.tenant_id
        FROM {{schema}}.tenants t WITH (UPDLOCK, HOLDLOCK, FORCESEEK (ux_tenants_name (tenant_name)))
        WHERE t.tenant_name = @p_tenant_name;

        IF @tenant_id IS NULL
            BEGIN
                INSERT INTO {{schema}}.tenants (
                    tenant_name, display_name, description, tenant_status_code, created_at_utc, modified_at_utc, version
                )
                VALUES (@p_tenant_name, NULL, NULL, 10 /* TenantStatusCode.Active */, @now, @now, 0);
                SET @tenant_id = CAST(SCOPE_IDENTITY() AS INT);
            END;
    END;

IF @p_scheduled_delivery_code = 10 /* ScheduledDeliveryCode.Permanent */
    BEGIN
        SELECT @slot_id = j.job_id
        FROM {{schema}}.jobs j WITH (INDEX (ux_jobs_slot), FORCESEEK)
        WHERE j.definition_id = @p_definition_id AND j.job_kind_code = 20 /* JobKindCode.Permanent */;

        IF @slot_id IS NULL
            BEGIN
                INSERT INTO {{schema}}.jobs (
                    job_kind_code, job_ref, lineage_root_job_id, parent_job_id, correlation_key,
                    namespace_id, definition_id,
                    input_format_id, input,
                    concurrency_key, event_recording_code,
                    created_at_utc
                )
                SELECT
                    20 /* JobKindCode.Permanent */, @p_slot_job_ref, NULL, NULL, NULL,
                    @p_namespace_id, jd.definition_id,
                    jd.default_input_format_id, jd.default_input,
                    NULL, jd.event_recording_code_effective,
                    @now
                FROM {{schema}}.definitions jd WITH (FORCESEEK)
                WHERE jd.definition_id = @p_definition_id;
                SET @slot_id = CAST(SCOPE_IDENTITY() AS BIGINT);

                INSERT INTO {{schema}}.jobs_state (
                    job_id, namespace_id, job_status_code, job_priority_code, next_run_at_utc,
                    execution_number, failure_count, retention_until_utc,
                    modified_at_utc, version
                )
                SELECT
                    @slot_id, @p_namespace_id, 40 /* JobStatusCode.Idle */, jd.job_priority_code_effective, NULL,
                    0, 0, NULL,
                    @now, 0
                FROM {{schema}}.definitions jd WITH (FORCESEEK)
                WHERE jd.definition_id = @p_definition_id;
            END;
    END;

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
            @p_namespace_id, @slot_id, @p_definition_id, @p_schedule_name, 20 /* ScheduleOriginCode.Dynamic */,
            @p_expression, @p_time_zone_id, @p_expression_kind_code, @p_misfire_strategy_code,
            @p_interval_anchor_at_utc, @p_timing_fingerprint,
            @p_max_outstanding, @p_full_behavior_code, @p_expire_after_seconds, @p_expire_action_code,
            @p_availability_calendar_name, @p_start_at_utc, @p_end_before_utc,
            @tenant_id, @p_input_format_id, @p_input,
            10 /* ScheduleStatusCode.Active */, NULL, @p_description,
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
            CASE WHEN @p_next_occurrence_at_utc IS NULL THEN 30 /* ScheduleEvaluationStatusCode.Exhausted */ ELSE 10 /* ScheduleEvaluationStatusCode.Scheduled */ END,
            0,
            0, @now
        );
    END
ELSE
    BEGIN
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
                    CASE WHEN s.job_id IS NULL THEN 3 /* EntityCode.Definition */ ELSE 4 /* EntityCode.Job */ END,
                    COALESCE(s.job_id, s.definition_id),
                    s.definition_id, @tenant_id, j.lineage_root_job_id,
                    r.execution_number,
                    @p_actor, 1 /* JobPayloadFormat.Json */, @p_retimed_details
                FROM {{schema}}.schedules s WITH (FORCESEEK)
                LEFT JOIN {{schema}}.jobs j WITH (FORCESEEK) ON j.job_id = s.job_id
                LEFT JOIN {{schema}}.jobs_state r WITH (FORCESEEK) ON r.job_id = s.job_id
                WHERE s.schedule_id = @schedule_id;

                UPDATE st
                SET
                    next_occurrence_at_utc = @p_next_occurrence_at_utc,
                    next_evaluation_at_utc = CASE WHEN s.schedule_status_code = 30 /* ScheduleStatusCode.Paused */ THEN s.paused_until_utc ELSE @p_next_occurrence_at_utc END,
                    evaluation_status_code = CASE WHEN @p_next_occurrence_at_utc IS NULL THEN 30 /* ScheduleEvaluationStatusCode.Exhausted */ ELSE 10 /* ScheduleEvaluationStatusCode.Scheduled */ END,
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
                    evaluation_status_code = 10 /* ScheduleEvaluationStatusCode.Scheduled */,
                    version = st.version + 1,
                    modified_at_utc = @now
                FROM {{schema}}.schedules_state st WITH (FORCESEEK)
                WHERE st.schedule_id = @schedule_id;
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
        WHERE s.schedule_id = @schedule_id AND s.schedule_origin_code = 20 /* ScheduleOriginCode.Dynamic */;
    END;

INSERT INTO {{schema}}.events (
    event_code, created_at_utc, namespace_id,
    entity_code, entity_id,
    definition_id, tenant_id, lineage_root_job_id,
    execution_number,
    event_message, actor, details_format_id, details
)
SELECT
    49 /* EventCode.ScheduleUpserted */, @now, @p_namespace_id,
    CASE WHEN s.job_id IS NULL THEN 3 /* EntityCode.Definition */ ELSE 4 /* EntityCode.Job */ END,
    COALESCE(s.job_id, s.definition_id),
    s.definition_id, s.tenant_id, j.lineage_root_job_id,
    r.execution_number,
    @p_event_message, @p_actor, @p_details_format_id, @p_details
FROM {{schema}}.schedules s WITH (FORCESEEK)
LEFT JOIN {{schema}}.jobs j WITH (FORCESEEK) ON j.job_id = s.job_id
LEFT JOIN {{schema}}.jobs_state r WITH (FORCESEEK) ON r.job_id = s.job_id
WHERE s.schedule_id = @schedule_id;

SELECT
    s.schedule_status_code AS status,
    s.paused_until_utc,
    st.next_occurrence_at_utc,
    s.version AS version
FROM {{schema}}.schedules s WITH (FORCESEEK)
INNER JOIN {{schema}}.schedules_state st WITH (FORCESEEK) ON st.schedule_id = s.schedule_id
WHERE s.schedule_id = @schedule_id;
