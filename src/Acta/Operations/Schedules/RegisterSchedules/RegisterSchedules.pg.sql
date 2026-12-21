/* The namespace's schedule lock, exclusive, before any row lock (docs/sql-internals.md, "Schedule lock"). */
/* One batch, one transaction; only the final SELECT selects a column. */
SELECT FROM pg_advisory_xact_lock({{schedules_lock_key}}, @p_namespace_id) AS register_schedules_lock;

-- The existing slots' state rows, in id order, before any statement below writes their jobs rows
-- (docs/sql-internals.md, "Job lock order"): a deploy never holds a slot's jobs row while it waits for a state
-- row.
SELECT
FROM unnest(ARRAY(
    SELECT j.job_id
    FROM {{schema}}.jobs AS j
    WHERE j.definition_id = ANY(@p_d_definition_id) AND j.job_kind_code = 20 /* JobKind.Permanent */
    ORDER BY j.job_id
)) AS k (job_id)
CROSS JOIN LATERAL (
    SELECT r.job_id
    FROM {{schema}}.jobs_state AS r
    WHERE r.job_id = k.job_id
    FOR UPDATE OF r
) register_schedules_lock;

-- The permanent jobs whose input this deploy changes, read before the write below overwrites it. An input write
-- moves the job's version, as an input update does, so one checked against the version it read never lands
-- unseen.
SELECT FROM set_config('acta.register_schedules_input_changed', ARRAY(
    SELECT j.job_id
    FROM unnest(@p_d_definition_id, @p_d_input_format_id, @p_d_input) AS d(definition_id, input_format_id, input)
    INNER JOIN {{schema}}.jobs AS j ON j.definition_id = d.definition_id AND j.job_kind_code = 20 /* JobKind.Permanent */
    WHERE j.input_format_id <> d.input_format_id OR j.input IS DISTINCT FROM d.input
)::text, true);

/* The slot's event recording is the definition row's effective recording, so an override committed after this
   worker read its catalog stands. */
/* It is read under the schedule lock. */
UPDATE {{schema}}.jobs AS j
SET
    input_format_id = d.input_format_id,
    input = d.input,
    event_recording_code = jd.event_recording_code_effective
FROM unnest(@p_d_definition_id, @p_d_input_format_id, @p_d_input, @p_d_scheduled_delivery_code)
    AS d(definition_id, input_format_id, input, scheduled_delivery_code)
INNER JOIN {{schema}}.definitions AS jd ON jd.definition_id = d.definition_id
WHERE
    j.definition_id = d.definition_id
    AND j.job_kind_code = 20 /* JobKind.Permanent */
    AND d.scheduled_delivery_code = 10 /* ScheduledDelivery.Permanent */;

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
    created_at_utc)
SELECT
    20 /* JobKind.Permanent */,
    d.job_ref,
    NULL,
    NULL,
    NULL,
    @p_namespace_id,
    d.definition_id,
    d.input_format_id,
    d.input,
    NULL,
    jd.event_recording_code_effective,
    statement_timestamp()
FROM unnest(@p_d_job_ref, @p_d_definition_id, @p_d_input_format_id, @p_d_input, @p_d_scheduled_delivery_code)
    AS d(job_ref, definition_id, input_format_id, input, scheduled_delivery_code)
INNER JOIN {{schema}}.definitions AS jd ON jd.definition_id = d.definition_id
WHERE
    -- A PerOccurrence definition has no slot: each admitted occurrence is a root of its own.
    d.scheduled_delivery_code = 10 /* ScheduledDelivery.Permanent */
    -- Only when the slot is absent: the conflict clause alone takes a jobs.job_id on every deploy for a slot already
    -- there.
    AND NOT EXISTS (
        SELECT 1
        FROM {{schema}}.jobs AS j
        WHERE j.definition_id = d.definition_id AND j.job_kind_code = 20 /* JobKind.Permanent */
    )
ORDER BY d.definition_id
ON CONFLICT (definition_id) WHERE job_kind_code = 20 /* JobKind.Permanent */ DO NOTHING;

-- The definition's slot, inserted by this call or found by its kind.
SELECT FROM set_config('acta.register_schedules_slots', COALESCE((
    SELECT json_agg(u)::text
    FROM (
        SELECT j.definition_id, j.job_id AS slot_id
        FROM unnest(@p_d_definition_id, @p_d_scheduled_delivery_code) AS d(definition_id, scheduled_delivery_code)
        INNER JOIN {{schema}}.jobs AS j ON j.definition_id = d.definition_id AND j.job_kind_code = 20 /* JobKind.Permanent */
        WHERE d.scheduled_delivery_code = 10 /* ScheduledDelivery.Permanent */
    ) u
), '[]'), true);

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
    version)
SELECT
    sl.slot_id,
    @p_namespace_id,
    40 /* JobStatus.Idle */,
    jd.job_priority_code_effective,
    NULL,
    0,
    0,
    NULL,
    statement_timestamp(),
    0
FROM unnest(@p_d_definition_id) AS d(definition_id)
INNER JOIN json_to_recordset(current_setting('acta.register_schedules_slots')::json) AS sl (definition_id INT4, slot_id BIGINT)
    ON sl.definition_id = d.definition_id
INNER JOIN {{schema}}.definitions AS jd ON jd.definition_id = d.definition_id
-- The slot rows lock in key order: a completion that settles a child locks its slot parent's row
-- without the schedule lock.
ORDER BY sl.slot_id
ON CONFLICT (job_id) DO UPDATE SET
    job_priority_code = EXCLUDED.job_priority_code,
    modified_at_utc = statement_timestamp(),
    version = {{schema}}.jobs_state.version + 1
WHERE
    -- The declaration's priority reaches a slot between firings; one an attempt or an operator holds keeps its own.
    {{schema}}.jobs_state.job_status_code = 40 /* JobStatus.Idle */
    AND {{schema}}.jobs_state.job_priority_code IS DISTINCT FROM EXCLUDED.job_priority_code;

UPDATE {{schema}}.jobs_state AS r
SET
    modified_at_utc = statement_timestamp(),
    version = r.version + 1
WHERE r.job_id = ANY(current_setting('acta.register_schedules_input_changed')::BIGINT[]);

/* A schedule whose timing changed, or that a deploy brings back from orphaning, is retimed: undecided
   occurrences of the old stream are discarded and the plan's cursor is the first of the new. */
/* Written at every recording level, and before the declaration, which overwrites the fingerprint and status the
   retime is decided by. */
INSERT INTO {{schema}}.events (
    event_code, created_at_utc, namespace_id,
    entity_code, entity_id,
    definition_id, tenant_id, lineage_root_job_id,
    execution_number,
    details_format_id, details
)
SELECT
    40 /* EventCode.ScheduleRetimed */, statement_timestamp(), @p_namespace_id,
    4 /* EntityKind.Job */, s.job_id,
    s.definition_id, j.tenant_id, COALESCE(j.lineage_root_job_id, j.job_id),
    r.execution_number,
    1 /* JobPayloadFormat.Json */, convert_to('{"schedule":"' || s.schedule_name || '"}', 'UTF8')
FROM unnest(@p_s_definition_id, @p_s_schedule_name, @p_s_timing_fingerprint) AS src(definition_id, schedule_name, timing_fingerprint)
INNER JOIN {{schema}}.schedules AS s ON s.definition_id = src.definition_id AND s.schedule_name = src.schedule_name
INNER JOIN {{schema}}.jobs AS j ON j.job_id = s.job_id
INNER JOIN {{schema}}.jobs_state AS r ON r.job_id = s.job_id
WHERE
    (
        s.schedule_origin_code = 10 /* ScheduleOrigin.Declared */
        AND (s.timing_fingerprint <> src.timing_fingerprint OR s.schedule_status_code = 240 /* ScheduleStatus.Orphaned */)
    )
    OR (s.schedule_origin_code = 20 /* ScheduleOrigin.Dynamic */ AND s.timing_fingerprint = 'retired');

-- A schedule with no slot records its retime against its definition.
INSERT INTO {{schema}}.events (
    event_code, created_at_utc, namespace_id,
    entity_code, entity_id,
    definition_id, tenant_id,
    details_format_id, details
)
SELECT
    40 /* EventCode.ScheduleRetimed */, statement_timestamp(), @p_namespace_id,
    3 /* EntityKind.Definition */, s.definition_id,
    s.definition_id, s.tenant_id,
    1 /* JobPayloadFormat.Json */, convert_to('{"schedule":"' || s.schedule_name || '"}', 'UTF8')
FROM unnest(@p_s_definition_id, @p_s_schedule_name, @p_s_timing_fingerprint) AS src(definition_id, schedule_name, timing_fingerprint)
INNER JOIN {{schema}}.schedules AS s ON s.definition_id = src.definition_id AND s.schedule_name = src.schedule_name
WHERE
    s.job_id IS NULL
    AND (
        (
            s.schedule_origin_code = 10 /* ScheduleOrigin.Declared */
            AND (s.timing_fingerprint <> src.timing_fingerprint OR s.schedule_status_code = 240 /* ScheduleStatus.Orphaned */)
        )
        OR (s.schedule_origin_code = 20 /* ScheduleOrigin.Dynamic */ AND s.timing_fingerprint = 'retired')
    );

-- The cursor is written on a retime, from the plan, on a comeback from orphaning, and when reviving retired dynamic
-- schedules. A suspended tenant's dynamic schedule stays parked out of ix_schedules_state_due until resumed.
UPDATE {{schema}}.schedules_state AS st
SET
    next_occurrence_at_utc = src.next_occurrence_at_utc,
    next_evaluation_at_utc = CASE
        WHEN s.schedule_status_code = 30 /* ScheduleStatus.Paused */ THEN s.paused_until_utc
        WHEN tn.tenant_status_code IS NOT NULL AND tn.tenant_status_code <> 10 /* TenantStatus.Active */ THEN NULL
        ELSE src.next_occurrence_at_utc
    END,
    evaluation_status_code = CASE WHEN src.next_occurrence_at_utc IS NULL THEN 30 /* ScheduleEvaluationStatus.Exhausted */ ELSE 10 /* ScheduleEvaluationStatus.Scheduled */ END,
    version = st.version + 1,
    modified_at_utc = statement_timestamp()
FROM unnest(@p_s_definition_id, @p_s_schedule_name, @p_s_timing_fingerprint, @p_s_next_occurrence_at_utc)
    AS src(definition_id, schedule_name, timing_fingerprint, next_occurrence_at_utc)
INNER JOIN {{schema}}.schedules AS s ON s.definition_id = src.definition_id AND s.schedule_name = src.schedule_name
LEFT JOIN {{schema}}.tenants AS tn ON tn.tenant_id = s.tenant_id
WHERE
    st.schedule_id = s.schedule_id
    AND (
        (
            s.schedule_origin_code = 10 /* ScheduleOrigin.Declared */
            AND (
                s.timing_fingerprint <> src.timing_fingerprint
                OR s.schedule_status_code = 240 /* ScheduleStatus.Orphaned */
            )
        )
        OR (s.schedule_origin_code = 20 /* ScheduleOrigin.Dynamic */ AND s.timing_fingerprint = 'retired')
    );

-- A parked schedule waits for a settlement, or for the wake its pausing expiry set. A declaration that changes its
-- capacity or its expiry wakes it instead, so the admitter decides it under the new one; its cursor and an operator's
-- pause are left alone. Written before the declaration overwrites what this compares.
UPDATE {{schema}}.schedules_state AS st
SET
    next_evaluation_at_utc = statement_timestamp(),
    evaluation_status_code = 10 /* ScheduleEvaluationStatus.Scheduled */,
    version = st.version + 1,
    modified_at_utc = statement_timestamp()
FROM unnest(
    @p_s_definition_id, @p_s_schedule_name, @p_s_max_outstanding, @p_s_full_behavior_code,
    @p_s_expire_after_seconds, @p_s_expire_action_code)
AS src(
    definition_id, schedule_name, max_outstanding, full_behavior_code,
    expire_after_seconds, expire_action_code)
INNER JOIN {{schema}}.schedules AS s ON s.definition_id = src.definition_id AND s.schedule_name = src.schedule_name
WHERE
    st.schedule_id = s.schedule_id
    AND s.schedule_origin_code = 10 /* ScheduleOrigin.Declared */
    AND st.evaluation_status_code IN (20 /* ScheduleEvaluationStatus.WaitingForCapacity */, 50 /* ScheduleEvaluationStatus.JobUnavailable */)
    AND s.schedule_status_code = 10 /* ScheduleStatus.Active */
    AND (
        s.max_outstanding <> src.max_outstanding
        OR s.full_behavior_code <> src.full_behavior_code
        OR s.expire_after_seconds IS DISTINCT FROM src.expire_after_seconds
        OR s.expire_action_code IS DISTINCT FROM src.expire_action_code
    );

UPDATE {{schema}}.schedules AS tgt
SET
    expression = src.expression,
    time_zone_id = src.time_zone_id,
    expression_kind_code = src.expression_kind_code,
    misfire_strategy_code = src.misfire_strategy_code,
    interval_anchor_at_utc = src.interval_anchor_at_utc,
    timing_fingerprint = src.timing_fingerprint,
    max_outstanding = src.max_outstanding,
    full_behavior_code = src.full_behavior_code,
    expire_after_seconds = src.expire_after_seconds,
    expire_action_code = src.expire_action_code,
    availability_calendar_name = src.availability_calendar_name,
    start_at_utc = src.start_at_utc,
    end_before_utc = src.end_before_utc,
    schedule_status_code = CASE WHEN tgt.schedule_status_code = 240 /* ScheduleStatus.Orphaned */
        THEN 10 /* ScheduleStatus.Active */ ELSE tgt.schedule_status_code END,
    description = src.description,
    modified_at_utc = statement_timestamp(),
    version = tgt.version + 1
FROM unnest(
    @p_s_definition_id, @p_s_schedule_name, @p_s_expression, @p_s_time_zone,
    @p_s_expression_kind, @p_s_misfire, @p_s_description,
    @p_s_interval_anchor_at_utc, @p_s_timing_fingerprint, @p_s_max_outstanding, @p_s_full_behavior_code,
    @p_s_expire_after_seconds, @p_s_expire_action_code, @p_s_availability_calendar_name,
    @p_s_start_at_utc, @p_s_end_before_utc)
AS src(
    definition_id, schedule_name, expression, time_zone_id,
    expression_kind_code, misfire_strategy_code, description,
    interval_anchor_at_utc, timing_fingerprint, max_outstanding, full_behavior_code,
    expire_after_seconds, expire_action_code, availability_calendar_name,
    start_at_utc, end_before_utc)
INNER JOIN {{schema}}.schedules AS cur ON cur.definition_id = src.definition_id AND cur.schedule_name = src.schedule_name
WHERE
    tgt.schedule_id = cur.schedule_id
    AND tgt.schedule_origin_code = 10 /* ScheduleOrigin.Declared */
    AND (
        tgt.schedule_status_code = 240 /* ScheduleStatus.Orphaned */
        OR tgt.expression IS DISTINCT FROM src.expression
        OR tgt.time_zone_id IS DISTINCT FROM src.time_zone_id
        OR tgt.expression_kind_code IS DISTINCT FROM src.expression_kind_code
        OR tgt.misfire_strategy_code IS DISTINCT FROM src.misfire_strategy_code
        OR tgt.timing_fingerprint IS DISTINCT FROM src.timing_fingerprint
        OR tgt.max_outstanding IS DISTINCT FROM src.max_outstanding
        OR tgt.full_behavior_code IS DISTINCT FROM src.full_behavior_code
        OR tgt.expire_after_seconds IS DISTINCT FROM src.expire_after_seconds
        OR tgt.expire_action_code IS DISTINCT FROM src.expire_action_code
        OR tgt.availability_calendar_name IS DISTINCT FROM src.availability_calendar_name
        OR tgt.start_at_utc IS DISTINCT FROM src.start_at_utc
        OR tgt.end_before_utc IS DISTINCT FROM src.end_before_utc
        OR tgt.description IS DISTINCT FROM src.description
    );

-- Revive dynamic schedules whose definition was previously retired: restore only their fingerprint without touching
-- their runtime expression, tenant, input, or pause state.
UPDATE {{schema}}.schedules AS tgt
SET
    timing_fingerprint = src.timing_fingerprint,
    modified_at_utc = statement_timestamp(),
    version = tgt.version + 1
FROM unnest(@p_s_definition_id, @p_s_schedule_name, @p_s_timing_fingerprint)
    AS src(definition_id, schedule_name, timing_fingerprint)
WHERE
    tgt.definition_id = src.definition_id
    AND tgt.schedule_name = src.schedule_name
    AND tgt.schedule_origin_code = 20 /* ScheduleOrigin.Dynamic */
    AND tgt.timing_fingerprint = 'retired';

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
    schedule_status_code,
    paused_until_utc,
    description,
    created_at_utc,
    modified_at_utc,
    version)
SELECT
    @p_namespace_id,
    sl.slot_id,
    src.definition_id,
    src.schedule_name,
    10 /* ScheduleOrigin.Declared */,
    src.expression,
    src.time_zone_id,
    src.expression_kind_code,
    src.misfire_strategy_code,
    src.interval_anchor_at_utc,
    src.timing_fingerprint,
    src.max_outstanding,
    src.full_behavior_code,
    src.expire_after_seconds,
    src.expire_action_code,
    src.availability_calendar_name,
    src.start_at_utc,
    src.end_before_utc,
    10 /* ScheduleStatus.Active */,
    NULL,
    src.description,
    statement_timestamp(),
    statement_timestamp(),
    0
FROM unnest(
    @p_s_definition_id, @p_s_schedule_name, @p_s_expression, @p_s_time_zone,
    @p_s_expression_kind, @p_s_misfire, @p_s_description,
    @p_s_interval_anchor_at_utc, @p_s_timing_fingerprint, @p_s_max_outstanding, @p_s_full_behavior_code,
    @p_s_expire_after_seconds, @p_s_expire_action_code, @p_s_availability_calendar_name,
    @p_s_start_at_utc, @p_s_end_before_utc)
AS src(
    definition_id, schedule_name, expression, time_zone_id,
    expression_kind_code, misfire_strategy_code, description,
    interval_anchor_at_utc, timing_fingerprint, max_outstanding, full_behavior_code,
    expire_after_seconds, expire_action_code, availability_calendar_name,
    start_at_utc, end_before_utc)
-- A PerOccurrence definition's schedules have no slot, so their job_id is NULL.
LEFT JOIN json_to_recordset(current_setting('acta.register_schedules_slots')::json) AS sl (definition_id INT4, slot_id BIGINT)
    ON sl.definition_id = src.definition_id
-- Only when the schedule is absent: the conflict clause alone takes a schedules.schedule_id on every deploy for a
-- schedule already there.
WHERE NOT EXISTS (
    SELECT 1
    FROM {{schema}}.schedules AS tgt
    WHERE
        tgt.definition_id = src.definition_id
        AND tgt.schedule_name = src.schedule_name
)
ON CONFLICT (definition_id, schedule_name) DO NOTHING;

INSERT INTO {{schema}}.schedules_state (
    schedule_id,
    namespace_id,
    next_occurrence_at_utc,
    next_evaluation_at_utc,
    evaluation_status_code,
    outstanding_count,
    version,
    modified_at_utc)
SELECT
    s.schedule_id,
    @p_namespace_id,
    src.next_occurrence_at_utc,
    src.next_occurrence_at_utc,
    CASE WHEN src.next_occurrence_at_utc IS NULL THEN 30 /* ScheduleEvaluationStatus.Exhausted */ ELSE 10 /* ScheduleEvaluationStatus.Scheduled */ END,
    0,
    0,
    statement_timestamp()
FROM unnest(@p_s_definition_id, @p_s_schedule_name, @p_s_next_occurrence_at_utc)
    AS src(definition_id, schedule_name, next_occurrence_at_utc)
INNER JOIN {{schema}}.schedules AS s ON s.definition_id = src.definition_id AND s.schedule_name = src.schedule_name
ON CONFLICT (schedule_id) DO NOTHING;

WITH orphaned AS (
    UPDATE {{schema}}.schedules AS js
    SET
        schedule_status_code = 240 /* ScheduleStatus.Orphaned */,
        paused_until_utc = NULL,
        pause_message = NULL,
        modified_at_utc = statement_timestamp(),
        version = js.version + 1
    WHERE
        js.definition_id = ANY(@p_d_definition_id)
        AND js.schedule_origin_code = 10 /* ScheduleOrigin.Declared */
        AND js.schedule_status_code <> 240 /* ScheduleStatus.Orphaned */
        AND NOT EXISTS (
            SELECT 1
            FROM unnest(@p_s_definition_id, @p_s_schedule_name) AS src(definition_id, schedule_name)
            WHERE
                src.definition_id = js.definition_id
                AND src.schedule_name = js.schedule_name
        )
    RETURNING js.schedule_id, js.schedule_name, js.job_id, js.definition_id
),
parked AS (
    UPDATE {{schema}}.schedules_state AS st
    SET
        next_occurrence_at_utc = NULL,
        next_evaluation_at_utc = NULL,
        evaluation_status_code = 30 /* ScheduleEvaluationStatus.Exhausted */,
        version = st.version + 1,
        modified_at_utc = statement_timestamp()
    FROM orphaned AS o
    WHERE st.schedule_id = o.schedule_id
    RETURNING 1
)
-- A deploy that drops a schedule says so at every recording level, on its slot or, with none, on its definition.
INSERT INTO {{schema}}.events (
    event_code, created_at_utc, namespace_id,
    entity_code, entity_id,
    definition_id, tenant_id, lineage_root_job_id,
    execution_number,
    details_format_id, details
)
SELECT
    35 /* EventCode.ScheduleOrphaned */, statement_timestamp(), @p_namespace_id,
    CASE WHEN o.job_id IS NULL THEN 3 /* EntityKind.Definition */ ELSE 4 /* EntityKind.Job */ END,
    COALESCE(o.job_id, o.definition_id),
    o.definition_id, j.tenant_id, COALESCE(j.lineage_root_job_id, j.job_id),
    COALESCE(r.execution_number, 0),
    1 /* JobPayloadFormat.Json */, convert_to('{"schedule":"' || o.schedule_name || '"}', 'UTF8')
FROM orphaned AS o
LEFT JOIN {{schema}}.jobs AS j ON j.job_id = o.job_id
LEFT JOIN {{schema}}.jobs_state AS r ON r.job_id = o.job_id;

SELECT r.definition_id, r.slot_id
FROM json_to_recordset(current_setting('acta.register_schedules_slots')::json) AS r (definition_id INT4, slot_id BIGINT);
