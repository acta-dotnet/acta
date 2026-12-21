-- The permanent jobs whose input this deploy changes, read before the write below overwrites it. An input write
-- moves the job's version, as an input update does, so one checked against the version it read never lands
-- unseen.
DROP TABLE IF EXISTS temp._reg_input_changed;
CREATE TEMP TABLE _reg_input_changed AS
SELECT j.job_id
FROM json_each(@p_definitions) d
JOIN {{schema}}.jobs j
    ON j.definition_id = json_extract(d.value, '$.definition_id')
    AND j.job_kind_code = 20 /* JobKind.Permanent */
WHERE
    j.input_format_id <> json_extract(d.value, '$.input_format_id')
    OR j.input IS NOT (
        CASE
            WHEN json_extract(d.value, '$.input_format_id') <> 0 /* JobPayloadFormat.None */
                THEN COALESCE(substr(@p_inputs, json_extract(d.value, '$.input_at'), json_extract(d.value, '$.input_length')), X'')
        END
    );

-- The slot's event recording is the definition row's effective recording, so an override committed after this
-- worker read its catalog stands.
UPDATE {{schema}}.jobs AS j
SET
    input_format_id = json_extract(d.value, '$.input_format_id'),
    input = CASE
        WHEN json_extract(d.value, '$.input_format_id') <> 0 /* JobPayloadFormat.None */
            THEN COALESCE(substr(@p_inputs, json_extract(d.value, '$.input_at'), json_extract(d.value, '$.input_length')), X'')
    END,
    event_recording_code = jd.event_recording_code_effective
FROM json_each(@p_definitions) d
INNER JOIN {{schema}}.definitions jd ON jd.definition_id = json_extract(d.value, '$.definition_id')
WHERE
    j.definition_id = json_extract(d.value, '$.definition_id')
    AND j.job_kind_code = 20 /* JobKind.Permanent */
    AND json_extract(d.value, '$.scheduled_delivery_code') = 10 /* ScheduledDelivery.Permanent */;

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
    json_extract(d.value, '$.job_ref'),
    NULL,
    NULL,
    NULL,
    @p_namespace_id,
    json_extract(d.value, '$.definition_id'),
    json_extract(d.value, '$.input_format_id'),
    CASE
        WHEN json_extract(d.value, '$.input_format_id') <> 0 /* JobPayloadFormat.None */
            THEN COALESCE(substr(@p_inputs, json_extract(d.value, '$.input_at'), json_extract(d.value, '$.input_length')), X'')
    END,
    NULL,
    jd.event_recording_code_effective,
    {{now}}
FROM json_each(@p_definitions) d
INNER JOIN {{schema}}.definitions jd ON jd.definition_id = json_extract(d.value, '$.definition_id')
WHERE
    -- A PerOccurrence definition has no slot: each admitted occurrence is a root of its own.
    json_extract(d.value, '$.scheduled_delivery_code') = 10 /* ScheduledDelivery.Permanent */
    -- Only when the slot is absent: the conflict clause alone takes a jobs.job_id on every deploy for a slot already
    -- there.
    AND NOT EXISTS (
        SELECT 1
        FROM {{schema}}.jobs AS j
        WHERE j.definition_id = json_extract(d.value, '$.definition_id') AND j.job_kind_code = 20 /* JobKind.Permanent */
    )
ORDER BY json_extract(d.value, '$.definition_id')
ON CONFLICT (definition_id) WHERE job_kind_code = 20 /* JobKind.Permanent */ DO NOTHING;

DROP TABLE IF EXISTS temp._reg_slots;

-- The definition's slot, inserted by this call or found by its kind.
CREATE TEMP TABLE _reg_slots AS
SELECT json_extract(d.value, '$.definition_id') AS definition_id, j.job_id AS slot_id
FROM json_each(@p_definitions) d
JOIN {{schema}}.jobs j
    ON j.definition_id = json_extract(d.value, '$.definition_id')
    AND j.job_kind_code = 20 /* JobKind.Permanent */
WHERE json_extract(d.value, '$.scheduled_delivery_code') = 10 /* ScheduledDelivery.Permanent */;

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
    {{now}},
    0
FROM json_each(@p_definitions) d
JOIN temp._reg_slots sl ON sl.definition_id = json_extract(d.value, '$.definition_id')
JOIN {{schema}}.definitions jd
    ON jd.definition_id = json_extract(d.value, '$.definition_id')
ON CONFLICT (job_id) DO UPDATE SET
    job_priority_code = excluded.job_priority_code,
    modified_at_utc = {{now}},
    version = {{schema}}.jobs_state.version + 1
WHERE
    -- The declaration's priority reaches a slot between firings; one an attempt or an operator holds keeps its own.
    {{schema}}.jobs_state.job_status_code = 40 /* JobStatus.Idle */
    AND {{schema}}.jobs_state.job_priority_code IS NOT excluded.job_priority_code;

UPDATE {{schema}}.jobs_state
SET
    modified_at_utc = {{now}},
    version = version + 1
WHERE job_id IN (SELECT job_id FROM temp._reg_input_changed);

DROP TABLE IF EXISTS temp._reg_schedules;

CREATE TEMP TABLE _reg_schedules AS
SELECT
    sl.slot_id AS job_id,
    json_extract(s.value, '$.definition_id') AS definition_id,
    json_extract(s.value, '$.schedule_name') AS schedule_name,
    json_extract(s.value, '$.expression') AS expression,
    json_extract(s.value, '$.time_zone_id') AS time_zone_id,
    json_extract(s.value, '$.expression_kind_code') AS expression_kind_code,
    json_extract(s.value, '$.misfire_strategy_code') AS misfire_strategy_code,
    json_extract(s.value, '$.next_occurrence_at_utc') AS next_occurrence_at_utc,
    json_extract(s.value, '$.description') AS description,
    json_extract(s.value, '$.interval_anchor_at_utc') AS interval_anchor_at_utc,
    json_extract(s.value, '$.timing_fingerprint') AS timing_fingerprint,
    json_extract(s.value, '$.max_outstanding') AS max_outstanding,
    json_extract(s.value, '$.full_behavior_code') AS full_behavior_code,
    json_extract(s.value, '$.expire_after_seconds') AS expire_after_seconds,
    json_extract(s.value, '$.expire_action_code') AS expire_action_code,
    json_extract(s.value, '$.availability_calendar_name') AS availability_calendar_name,
    json_extract(s.value, '$.start_at_utc') AS start_at_utc,
    json_extract(s.value, '$.end_before_utc') AS end_before_utc
FROM json_each(@p_schedules) s
-- A PerOccurrence definition's schedules have no slot, so their job_id is NULL.
LEFT JOIN temp._reg_slots sl ON sl.definition_id = json_extract(s.value, '$.definition_id');

/* A schedule whose timing changed, or that a deploy brings back from orphaning, is retimed: undecided
   occurrences of the old stream are discarded and the plan's cursor is the first of the new. */
/* Written at every recording level, and before the declaration, which overwrites the fingerprint and status the
   retime is decided by. */
INSERT INTO {{schema}}.events (
    event_code, created_at_utc, namespace_id, entity_code, entity_id,
    definition_id, tenant_id, lineage_root_job_id, execution_number, details_format_id, details)
SELECT
    40 /* EventCode.ScheduleRetimed */, {{now}}, @p_namespace_id, 4 /* EntityKind.Job */, s.job_id,
    s.definition_id, j.tenant_id, COALESCE(j.lineage_root_job_id, j.job_id), r.execution_number,
    1 /* JobPayloadFormat.Json */, CAST('{"schedule":"' || s.schedule_name || '"}' AS BLOB)
FROM temp._reg_schedules src
JOIN {{schema}}.schedules s ON s.definition_id = src.definition_id AND s.schedule_name = src.schedule_name
JOIN {{schema}}.jobs j ON j.job_id = s.job_id
JOIN {{schema}}.jobs_state r ON r.job_id = s.job_id
WHERE
    (
        s.schedule_origin_code = 10 /* ScheduleOrigin.Declared */
        AND (s.timing_fingerprint <> src.timing_fingerprint OR s.schedule_status_code = 240 /* ScheduleStatus.Orphaned */)
    )
    OR (s.schedule_origin_code = 20 /* ScheduleOrigin.Dynamic */ AND s.timing_fingerprint = 'retired');

-- A schedule with no slot records its retime against its definition.
INSERT INTO {{schema}}.events (
    event_code, created_at_utc, namespace_id, entity_code, entity_id,
    definition_id, tenant_id, details_format_id, details)
SELECT
    40 /* EventCode.ScheduleRetimed */, {{now}}, @p_namespace_id, 3 /* EntityKind.Definition */, s.definition_id,
    s.definition_id, s.tenant_id, 1 /* JobPayloadFormat.Json */, CAST('{"schedule":"' || s.schedule_name || '"}' AS BLOB)
FROM temp._reg_schedules src
JOIN {{schema}}.schedules s ON s.definition_id = src.definition_id AND s.schedule_name = src.schedule_name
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
    modified_at_utc = {{now}}
FROM temp._reg_schedules src
JOIN {{schema}}.schedules s ON s.definition_id = src.definition_id AND s.schedule_name = src.schedule_name
LEFT JOIN {{schema}}.tenants tn ON tn.tenant_id = s.tenant_id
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
    next_evaluation_at_utc = {{now}},
    evaluation_status_code = 10 /* ScheduleEvaluationStatus.Scheduled */,
    version = st.version + 1,
    modified_at_utc = {{now}}
FROM temp._reg_schedules src
JOIN {{schema}}.schedules s ON s.definition_id = src.definition_id AND s.schedule_name = src.schedule_name
WHERE
    st.schedule_id = s.schedule_id
    AND s.schedule_origin_code = 10 /* ScheduleOrigin.Declared */
    AND st.evaluation_status_code IN (20 /* ScheduleEvaluationStatus.WaitingForCapacity */, 50 /* ScheduleEvaluationStatus.JobUnavailable */)
    AND s.schedule_status_code = 10 /* ScheduleStatus.Active */
    AND (
        s.max_outstanding <> src.max_outstanding
        OR s.full_behavior_code <> src.full_behavior_code
        OR s.expire_after_seconds IS NOT src.expire_after_seconds
        OR s.expire_action_code IS NOT src.expire_action_code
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
        THEN 10 /* ScheduleStatus.Active */
        ELSE tgt.schedule_status_code END,
    description = src.description,
    modified_at_utc = {{now}},
    version = tgt.version + 1
FROM temp._reg_schedules src
JOIN {{schema}}.schedules cur ON cur.definition_id = src.definition_id AND cur.schedule_name = src.schedule_name
WHERE
    tgt.schedule_id = cur.schedule_id
    AND tgt.schedule_origin_code = 10 /* ScheduleOrigin.Declared */
    AND (
        tgt.schedule_status_code = 240 /* ScheduleStatus.Orphaned */
        OR tgt.expression IS NOT src.expression
        OR tgt.time_zone_id IS NOT src.time_zone_id
        OR tgt.expression_kind_code IS NOT src.expression_kind_code
        OR tgt.misfire_strategy_code IS NOT src.misfire_strategy_code
        OR tgt.timing_fingerprint IS NOT src.timing_fingerprint
        OR tgt.max_outstanding IS NOT src.max_outstanding
        OR tgt.full_behavior_code IS NOT src.full_behavior_code
        OR tgt.expire_after_seconds IS NOT src.expire_after_seconds
        OR tgt.expire_action_code IS NOT src.expire_action_code
        OR tgt.availability_calendar_name IS NOT src.availability_calendar_name
        OR tgt.start_at_utc IS NOT src.start_at_utc
        OR tgt.end_before_utc IS NOT src.end_before_utc
        OR tgt.description IS NOT src.description
    );

-- Revive dynamic schedules whose definition was previously retired: restore only their fingerprint without touching
-- their runtime expression, tenant, input, or pause state.
UPDATE {{schema}}.schedules AS tgt
SET
    timing_fingerprint = src.timing_fingerprint,
    modified_at_utc = {{now}},
    version = tgt.version + 1
FROM temp._reg_schedules src
JOIN {{schema}}.schedules cur ON cur.definition_id = src.definition_id AND cur.schedule_name = src.schedule_name
WHERE
    tgt.schedule_id = cur.schedule_id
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
    src.job_id,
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
    {{now}},
    {{now}},
    0
FROM temp._reg_schedules src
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
    modified_at_utc,
    version)
SELECT
    s.schedule_id,
    @p_namespace_id,
    src.next_occurrence_at_utc,
    src.next_occurrence_at_utc,
    CASE WHEN src.next_occurrence_at_utc IS NULL THEN 30 /* ScheduleEvaluationStatus.Exhausted */ ELSE 10 /* ScheduleEvaluationStatus.Scheduled */ END,
    0,
    {{now}},
    0
FROM temp._reg_schedules src
JOIN {{schema}}.schedules s ON s.definition_id = src.definition_id AND s.schedule_name = src.schedule_name
WHERE true
ON CONFLICT (schedule_id) DO NOTHING;

DROP TABLE IF EXISTS temp._reg_orphaned;

CREATE TEMP TABLE _reg_orphaned AS
SELECT js.schedule_id
FROM json_each(@p_definitions) d
JOIN {{schema}}.schedules js ON js.definition_id = json_extract(d.value, '$.definition_id')
WHERE
    js.schedule_origin_code = 10 /* ScheduleOrigin.Declared */
    AND js.schedule_status_code <> 240 /* ScheduleStatus.Orphaned */
    AND NOT EXISTS (
        SELECT 1
        FROM temp._reg_schedules src
        WHERE
            src.definition_id = js.definition_id
            AND src.schedule_name = js.schedule_name
    );

UPDATE {{schema}}.schedules AS js
SET
    schedule_status_code = 240 /* ScheduleStatus.Orphaned */,
    paused_until_utc = NULL,
    pause_message = NULL,
    modified_at_utc = {{now}},
    version = js.version + 1
FROM temp._reg_orphaned o
WHERE js.schedule_id = o.schedule_id;

UPDATE {{schema}}.schedules_state AS st
SET
    next_occurrence_at_utc = NULL,
    next_evaluation_at_utc = NULL,
    evaluation_status_code = 30 /* ScheduleEvaluationStatus.Exhausted */,
    version = st.version + 1,
    modified_at_utc = {{now}}
FROM temp._reg_orphaned o
WHERE st.schedule_id = o.schedule_id;

-- A deploy that drops a schedule says so at every recording level, on its slot or, with none, on its definition.
INSERT INTO {{schema}}.events (
    event_code, created_at_utc, namespace_id, entity_code, entity_id,
    definition_id, tenant_id, lineage_root_job_id, execution_number, details_format_id, details)
SELECT
    35 /* EventCode.ScheduleOrphaned */, {{now}}, @p_namespace_id,
    CASE WHEN js.job_id IS NULL THEN 3 /* EntityKind.Definition */ ELSE 4 /* EntityKind.Job */ END,
    COALESCE(js.job_id, js.definition_id),
    js.definition_id, j.tenant_id, COALESCE(j.lineage_root_job_id, j.job_id), COALESCE(r.execution_number, 0),
    1 /* JobPayloadFormat.Json */, CAST('{"schedule":"' || js.schedule_name || '"}' AS BLOB)
FROM temp._reg_orphaned o
JOIN {{schema}}.schedules js ON js.schedule_id = o.schedule_id
LEFT JOIN {{schema}}.jobs j ON j.job_id = js.job_id
LEFT JOIN {{schema}}.jobs_state r ON r.job_id = js.job_id;

SELECT definition_id, slot_id FROM temp._reg_slots;
