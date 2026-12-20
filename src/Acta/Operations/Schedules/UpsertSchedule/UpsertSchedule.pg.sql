/* Runs in the caller's transaction. */
/* One batch; only the final SELECT selects a column. */
/* GetScheduleUpsertTarget already holds the namespace's schedule lock exclusive. */

-- Resolve an existing Active tenant when named; unknown or suspended tenants are rejected without creating rows.
SELECT FROM set_config(
    'acta.upsert_schedule_tenant_id',
    COALESCE(
        (
            SELECT t.tenant_id::TEXT
            FROM {{schema}}.tenants t
            WHERE
                @p_tenant_name IS NOT NULL
                AND t.tenant_name = @p_tenant_name
                AND t.tenant_status_code = 10 /* TenantStatus.Active */
            FOR KEY SHARE
        ),
        ''
    ),
    true
);

SELECT FROM set_config(
    'acta.upsert_schedule_tenant_ok',
    CASE
        WHEN @p_tenant_name IS NULL OR NULLIF(current_setting('acta.upsert_schedule_tenant_id'), '') IS NOT NULL THEN '1'
        ELSE '0'
    END,
    true
);

SELECT FROM set_config(
    'acta.upsert_schedule_changed',
    CASE
        WHEN current_setting('acta.upsert_schedule_tenant_ok') = '0' THEN '0'
        WHEN @p_existing_schedule_id IS NULL THEN '1'
        WHEN @p_retime OR @p_wake_parked THEN '1'
        WHEN EXISTS (
            SELECT 1
            FROM {{schema}}.schedules s
            WHERE
                s.schedule_id = @p_existing_schedule_id
                AND s.schedule_origin_code = 20 /* ScheduleOrigin.Dynamic */
                AND (
                    s.expression IS DISTINCT FROM @p_expression
                    OR s.time_zone_id IS DISTINCT FROM @p_time_zone_id
                    OR s.expression_kind_code IS DISTINCT FROM @p_expression_kind_code
                    OR s.misfire_strategy_code IS DISTINCT FROM @p_misfire_strategy_code
                    OR s.interval_anchor_at_utc IS DISTINCT FROM @p_interval_anchor_at_utc
                    OR s.timing_fingerprint IS DISTINCT FROM @p_timing_fingerprint
                    OR s.max_outstanding IS DISTINCT FROM @p_max_outstanding
                    OR s.full_behavior_code IS DISTINCT FROM @p_full_behavior_code
                    OR s.expire_after_seconds IS DISTINCT FROM @p_expire_after_seconds
                    OR s.expire_action_code IS DISTINCT FROM @p_expire_action_code
                    OR s.availability_calendar_name IS DISTINCT FROM @p_availability_calendar_name
                    OR s.start_at_utc IS DISTINCT FROM @p_start_at_utc
                    OR s.end_before_utc IS DISTINCT FROM @p_end_before_utc
                    OR s.tenant_id IS DISTINCT FROM NULLIF(current_setting('acta.upsert_schedule_tenant_id'), '')::INT4
                    OR s.input_format_id IS DISTINCT FROM @p_input_format_id
                    OR s.input IS DISTINCT FROM @p_input
                    OR s.description IS DISTINCT FROM @p_description
                )
        ) THEN '1'
        ELSE '0'
    END,
    true
);

-- Permanent delivery ensures the definition's permanent slot job exists (Idle) without altering an existing
-- slot.
INSERT INTO {{schema}}.jobs (
    job_kind_code,
    job_ref,
    lineage_root_job_id,
    parent_job_id,
    correlation_key,
    namespace_id,
    definition_id,
    input_format_id,
    input,
    concurrency_key,
    event_recording_code,
    created_at_utc
)
SELECT
    20 /* JobKind.Permanent */,
    @p_slot_job_ref,
    NULL,
    NULL,
    NULL,
    @p_namespace_id,
    jd.definition_id,
    jd.default_input_format_id,
    jd.default_input,
    NULL,
    jd.event_recording_code_effective,
    statement_timestamp()
FROM {{schema}}.definitions jd
WHERE
    current_setting('acta.upsert_schedule_changed') = '1'
    AND @p_scheduled_delivery_code = 10 /* ScheduledDelivery.Permanent */
    AND jd.definition_id = @p_definition_id
ON CONFLICT (definition_id) WHERE job_kind_code = 20 /* JobKind.Permanent */ DO NOTHING;

SELECT FROM set_config(
    'acta.upsert_schedule_slot_id',
    COALESCE(
        (
            SELECT j.job_id::TEXT
            FROM {{schema}}.jobs j
            WHERE
                current_setting('acta.upsert_schedule_changed') = '1'
                AND @p_scheduled_delivery_code = 10 /* ScheduledDelivery.Permanent */
                AND j.definition_id = @p_definition_id
                AND j.job_kind_code = 20 /* JobKind.Permanent */
        ),
        ''
    ),
    true
);

INSERT INTO {{schema}}.jobs_state (
    job_id,
    namespace_id,
    job_status_code,
    job_priority_code,
    next_run_at_utc,
    execution_number,
    failure_count,
    retention_until_utc,
    modified_at_utc,
    version
)
SELECT
    NULLIF(current_setting('acta.upsert_schedule_slot_id'), '')::BIGINT,
    @p_namespace_id,
    40 /* JobStatus.Idle */,
    jd.job_priority_code_effective,
    NULL,
    0,
    0,
    NULL,
    statement_timestamp(),
    0
FROM {{schema}}.definitions jd
WHERE
    current_setting('acta.upsert_schedule_changed') = '1'
    AND NULLIF(current_setting('acta.upsert_schedule_slot_id'), '') IS NOT NULL
    AND jd.definition_id = @p_definition_id
ON CONFLICT (job_id) DO NOTHING;

-- Insert path: create a new Dynamic schedule row and its initial schedules_state cursor.
WITH inserted AS (
    INSERT INTO {{schema}}.schedules (
        namespace_id,
        job_id,
        definition_id,
        schedule_name,
        schedule_origin_code,
        expression,
        time_zone_id,
        expression_kind_code,
        misfire_strategy_code,
        interval_anchor_at_utc,
        timing_fingerprint,
        max_outstanding,
        full_behavior_code,
        expire_after_seconds,
        expire_action_code,
        availability_calendar_name,
        start_at_utc,
        end_before_utc,
        tenant_id,
        input_format_id,
        input,
        schedule_status_code,
        paused_until_utc,
        description,
        created_at_utc,
        modified_at_utc,
        version
    )
    SELECT
        @p_namespace_id,
        NULLIF(current_setting('acta.upsert_schedule_slot_id'), '')::BIGINT,
        @p_definition_id,
        @p_schedule_name,
        20 /* ScheduleOrigin.Dynamic */,
        @p_expression,
        @p_time_zone_id,
        @p_expression_kind_code,
        @p_misfire_strategy_code,
        @p_interval_anchor_at_utc,
        @p_timing_fingerprint,
        @p_max_outstanding,
        @p_full_behavior_code,
        @p_expire_after_seconds,
        @p_expire_action_code,
        @p_availability_calendar_name,
        @p_start_at_utc,
        @p_end_before_utc,
        NULLIF(current_setting('acta.upsert_schedule_tenant_id'), '')::INT4,
        @p_input_format_id,
        @p_input,
        10 /* ScheduleStatus.Active */,
        NULL,
        @p_description,
        statement_timestamp(),
        statement_timestamp(),
        0
    WHERE
        current_setting('acta.upsert_schedule_changed') = '1'
        AND @p_existing_schedule_id IS NULL
    RETURNING schedule_id
)
SELECT FROM set_config(
    'acta.upsert_schedule_id',
    COALESCE((SELECT i.schedule_id::TEXT FROM inserted i), COALESCE(@p_existing_schedule_id::TEXT, '')),
    true
);

INSERT INTO {{schema}}.schedules_state (
    schedule_id,
    namespace_id,
    next_occurrence_at_utc,
    next_evaluation_at_utc,
    evaluation_status_code,
    outstanding_count,
    version,
    modified_at_utc
)
SELECT
    NULLIF(current_setting('acta.upsert_schedule_id'), '')::INT4,
    @p_namespace_id,
    @p_next_occurrence_at_utc,
    @p_next_occurrence_at_utc,
    CASE WHEN @p_next_occurrence_at_utc IS NULL THEN 30 /* ScheduleEvaluationStatus.Exhausted */ ELSE 10 /* ScheduleEvaluationStatus.Scheduled */ END,
    0,
    0,
    statement_timestamp()
WHERE
    current_setting('acta.upsert_schedule_changed') = '1'
    AND @p_existing_schedule_id IS NULL;

-- Update path: retime schedules_state (and record schedule.retimed) when timing changed, or wake parked state
-- when capacity/expiry changed, preserving Paused/paused_until_utc/pause_message on the config row.
INSERT INTO {{schema}}.events (
    event_code, created_at_utc, namespace_id,
    entity_code, entity_id,
    definition_id, tenant_id, lineage_root_job_id,
    execution_number,
    actor, details_format_id, details
)
SELECT
    40 /* EventCode.ScheduleRetimed */, statement_timestamp(), @p_namespace_id,
    CASE WHEN s.job_id IS NULL THEN 3 /* EntityKind.Definition */ ELSE 4 /* EntityKind.Job */ END,
    COALESCE(s.job_id, s.definition_id),
    s.definition_id, NULLIF(current_setting('acta.upsert_schedule_tenant_id'), '')::INT4, COALESCE(j.lineage_root_job_id, j.job_id),
    r.execution_number,
    @p_actor, 1 /* JobPayloadFormat.Json */, @p_retimed_details
FROM {{schema}}.schedules s
LEFT JOIN {{schema}}.jobs j ON j.job_id = s.job_id
LEFT JOIN {{schema}}.jobs_state r ON r.job_id = s.job_id
WHERE
    current_setting('acta.upsert_schedule_changed') = '1'
    AND @p_existing_schedule_id IS NOT NULL
    AND @p_retime
    AND s.schedule_id = @p_existing_schedule_id;

UPDATE {{schema}}.schedules_state st
SET
    next_occurrence_at_utc = @p_next_occurrence_at_utc,
    next_evaluation_at_utc = CASE WHEN s.schedule_status_code = 30 /* ScheduleStatus.Paused */ THEN s.paused_until_utc ELSE @p_next_occurrence_at_utc END,
    evaluation_status_code = CASE WHEN @p_next_occurrence_at_utc IS NULL THEN 30 /* ScheduleEvaluationStatus.Exhausted */ ELSE 10 /* ScheduleEvaluationStatus.Scheduled */ END,
    version = st.version + 1,
    modified_at_utc = statement_timestamp()
FROM {{schema}}.schedules s
WHERE
    current_setting('acta.upsert_schedule_changed') = '1'
    AND @p_existing_schedule_id IS NOT NULL
    AND @p_retime
    AND st.schedule_id = @p_existing_schedule_id
    AND s.schedule_id = st.schedule_id;

UPDATE {{schema}}.schedules_state st
SET
    next_evaluation_at_utc = statement_timestamp(),
    evaluation_status_code = 10 /* ScheduleEvaluationStatus.Scheduled */,
    version = st.version + 1,
    modified_at_utc = statement_timestamp()
WHERE
    current_setting('acta.upsert_schedule_changed') = '1'
    AND @p_existing_schedule_id IS NOT NULL
    AND NOT @p_retime
    AND @p_wake_parked
    AND st.schedule_id = @p_existing_schedule_id;

/* Reassigning a tenant-parked schedule to an Active tenant (or tenantless) without retiming restores its due
   cursor as the tenant's resume would: a paused schedule at its pause end, one that waits for capacity or its job or
   was resumed at once, any other at its next occurrence. */
UPDATE {{schema}}.schedules_state st
SET
    next_evaluation_at_utc = CASE
        WHEN s.schedule_status_code = 30 /* ScheduleStatus.Paused */ THEN s.paused_until_utc
        WHEN st.evaluation_status_code IN (
            20 /* ScheduleEvaluationStatus.WaitingForCapacity */,
            50 /* ScheduleEvaluationStatus.JobUnavailable */,
            60 /* ScheduleEvaluationStatus.Resumed */
        )
            THEN statement_timestamp()
        ELSE st.next_occurrence_at_utc
    END,
    version = st.version + 1,
    modified_at_utc = statement_timestamp()
FROM {{schema}}.schedules s
WHERE
    current_setting('acta.upsert_schedule_changed') = '1'
    AND @p_existing_schedule_id IS NOT NULL
    AND NOT @p_retime
    AND NOT @p_wake_parked
    AND st.schedule_id = @p_existing_schedule_id
    AND s.schedule_id = st.schedule_id
    AND st.next_evaluation_at_utc IS NULL
    AND (
        (s.schedule_status_code = 30 /* ScheduleStatus.Paused */ AND s.paused_until_utc IS NOT NULL)
        OR (
            s.schedule_status_code = 10 /* ScheduleStatus.Active */
            AND st.next_occurrence_at_utc IS NOT NULL
            AND st.evaluation_status_code <> 30 /* ScheduleEvaluationStatus.Exhausted */
        )
    );

UPDATE {{schema}}.schedules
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
    tenant_id = NULLIF(current_setting('acta.upsert_schedule_tenant_id'), '')::INT4,
    input_format_id = @p_input_format_id,
    input = @p_input,
    description = @p_description,
    modified_at_utc = statement_timestamp(),
    version = version + 1
WHERE
    current_setting('acta.upsert_schedule_changed') = '1'
    AND @p_existing_schedule_id IS NOT NULL
    AND schedule_id = @p_existing_schedule_id
    AND schedule_origin_code = 20 /* ScheduleOrigin.Dynamic */;

INSERT INTO {{schema}}.events (
    event_code, created_at_utc, namespace_id,
    entity_code, entity_id,
    definition_id, tenant_id, lineage_root_job_id,
    execution_number,
    event_message, actor, details_format_id, details
)
SELECT
    43 /* EventCode.ScheduleUpserted */, statement_timestamp(), @p_namespace_id,
    CASE WHEN s.job_id IS NULL THEN 3 /* EntityKind.Definition */ ELSE 4 /* EntityKind.Job */ END,
    COALESCE(s.job_id, s.definition_id),
    s.definition_id, s.tenant_id, COALESCE(j.lineage_root_job_id, j.job_id),
    r.execution_number,
    @p_event_message, @p_actor, @p_details_format_id, @p_details
FROM {{schema}}.schedules s
LEFT JOIN {{schema}}.jobs j ON j.job_id = s.job_id
LEFT JOIN {{schema}}.jobs_state r ON r.job_id = s.job_id
WHERE
    current_setting('acta.upsert_schedule_changed') = '1'
    AND s.schedule_id = NULLIF(current_setting('acta.upsert_schedule_id'), '')::INT4;

SELECT
    CASE
        WHEN current_setting('acta.upsert_schedule_tenant_ok') = '0' THEN 3 /* ControlAction.Rejected */
        WHEN current_setting('acta.upsert_schedule_changed') = '1' THEN 1 /* ControlAction.Applied */
        ELSE 6 /* ControlAction.AlreadyInState */
    END::SMALLINT AS action,
    s.schedule_status_code AS status,
    s.paused_until_utc,
    st.next_occurrence_at_utc,
    s.version AS version
FROM (SELECT 1) one
LEFT JOIN {{schema}}.schedules s
    ON current_setting('acta.upsert_schedule_tenant_ok') = '1'
    AND s.schedule_id = NULLIF(current_setting('acta.upsert_schedule_id'), '')::INT4
LEFT JOIN {{schema}}.schedules_state st ON st.schedule_id = s.schedule_id;
