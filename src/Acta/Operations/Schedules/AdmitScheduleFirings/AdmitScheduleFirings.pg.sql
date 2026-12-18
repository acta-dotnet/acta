/* The namespace's schedule lock, shared, before any row lock (docs/sql-internals.md, "Schedule lock"), then the
   slots' jobs_state rows in id order, then the schedules' state rows in id order, then the roots and envelopes,
   as a settlement takes them. */
/* One batch, one owned transaction; only the final SELECT selects a column. The slot rows are written back as
   locked (same doc, "A read after a lock"). */
SELECT FROM pg_advisory_xact_lock_shared({{schedules_lock_key}}, @p_namespace_id) AS admit_schedule_firings_lock;

WITH admit_schedule_firings_lock AS (
    SELECT r.job_id
    FROM unnest(ARRAY(
        SELECT g.job_id
        FROM json_to_recordset(@p_groups::json) AS g (job_id BIGINT)
        WHERE g.job_id IS NOT NULL
        ORDER BY g.job_id
    )) AS k (job_id)
    CROSS JOIN LATERAL (
        SELECT r.job_id
        FROM {{schema}}.jobs_state r
        WHERE r.job_id = k.job_id
        FOR UPDATE OF r
    ) r
)
UPDATE {{schema}}.jobs_state r
SET failure_count = r.failure_count
FROM admit_schedule_firings_lock k
WHERE r.job_id = k.job_id;

-- Every schedule state the plan touches whose declaration exists, a member's or a per-occurrence group's own, in
-- id order.
SELECT
FROM set_config('acta.admit_schedule_firings_locked', ARRAY(
    SELECT st.schedule_id
    FROM unnest(ARRAY(
        SELECT s.schedule_id
        FROM {{schema}}.schedules s
        WHERE s.schedule_id IN (
            SELECT a.schedule_id FROM json_to_recordset(@p_rows::json) AS a (schedule_id INT4)
            UNION
            SELECT g.schedule_id FROM json_to_recordset(@p_groups::json) AS g (schedule_id INT4) WHERE g.schedule_id IS NOT NULL
        )
        ORDER BY s.schedule_id
    )) AS k (schedule_id)
    CROSS JOIN LATERAL (
        SELECT st.schedule_id
        FROM {{schema}}.schedules_state st
        WHERE st.schedule_id = k.schedule_id
        FOR UPDATE OF st
    ) st
)::TEXT, true) AS admit_schedule_firings_lock;

-- A group applies whole or not at all: a slot, a member, or a per-occurrence schedule's own state another writer
-- moved since the plan read it replans; the state version is what every settlement bumps, and the declaration's
-- is what a capacity or policy change bumps, so what the plan applied still holds.
WITH slots AS (
    -- An admitting slot group needs the slot Idle at the version it read; a cursor-only group needs only the
    -- version.
    SELECT g.job_id, r.version = g.expected_job_version AND (NOT g.admit OR r.job_status_code = 40 /* JobStatus.Idle */) AS valid
    FROM json_to_recordset(@p_groups::json) AS g (job_id BIGINT, expected_job_version BIGINT, admit BOOLEAN)
    INNER JOIN {{schema}}.jobs_state r ON r.job_id = g.job_id
    WHERE g.job_id IS NOT NULL
),
states AS (
    -- A declaration is written under the schedule lock held exclusive or under its state row, held here, so its version
    -- reads settled.
    SELECT st.schedule_id, st.version, s.version AS schedule_version
    FROM {{schema}}.schedules_state st
    INNER JOIN {{schema}}.schedules s ON s.schedule_id = st.schedule_id
    WHERE st.schedule_id IN (
        SELECT a.schedule_id FROM json_to_recordset(@p_rows::json) AS a (schedule_id INT4)
        UNION
        SELECT g.schedule_id FROM json_to_recordset(@p_groups::json) AS g (schedule_id INT4) WHERE g.schedule_id IS NOT NULL
    )
)
SELECT
FROM set_config('acta.admit_schedule_firings_valid', ARRAY(
    SELECT g.ordinal
    FROM json_to_recordset(@p_groups::json) AS g (ordinal INT4, job_id BIGINT, schedule_id INT4, expected_state_version BIGINT)
    LEFT JOIN slots s ON s.job_id = g.job_id
    LEFT JOIN states gs ON gs.schedule_id = g.schedule_id
    WHERE
        CASE WHEN g.job_id IS NOT NULL THEN s.valid ELSE gs.version = g.expected_state_version END
        AND NOT EXISTS (
            SELECT 1
            FROM json_to_recordset(@p_rows::json)
                AS a (group_ordinal INT4, schedule_id INT4, expected_version BIGINT, expected_schedule_version BIGINT)
            LEFT JOIN states x ON x.schedule_id = a.schedule_id
            WHERE
                a.group_ordinal = g.ordinal
                AND (x.schedule_id IS NULL OR x.version <> a.expected_version OR x.schedule_version <> a.expected_schedule_version)
        )
        /* A suspended namespace admits nothing. */
        /* A suspension holds the lock exclusive, so it committed before this statement read the status, or waits for
           this transaction. */
        AND EXISTS (
            SELECT 1 FROM {{schema}}.namespaces n
            WHERE n.namespace_id = @p_namespace_id AND n.namespace_status_code = 10 /* NamespaceStatus.Active */
        )
        -- A suspended tenant admits nothing: the schedule holds until the tenant resumes.
        AND (
            g.job_id IS NOT NULL
            OR NOT EXISTS (
                SELECT 1
                FROM {{schema}}.schedules js
                INNER JOIN {{schema}}.tenants t ON t.tenant_id = js.tenant_id
                WHERE js.schedule_id = g.schedule_id AND t.tenant_status_code <> 10 /* TenantStatus.Active */
            )
        )
)::TEXT, true);

/* An occurrence whose root already exists is not admitted again: its group still moves the cursor past it, and
   writes no root, state row, envelope, charge, or admission event. */
/* Every admission of the schedule holds its state row, so no other root under that key can land before this
   transaction ends. */
SELECT
FROM set_config('acta.admit_schedule_firings_rooted', ARRAY(
    SELECT g.ordinal
    FROM json_to_recordset(@p_groups::json) AS g (ordinal INT4, job_id BIGINT, admit BOOLEAN, idempotency_key VARCHAR)
    WHERE
        g.admit
        AND g.job_id IS NULL
        AND EXISTS (
            SELECT 1
            FROM {{schema}}.jobs d
            WHERE
                d.namespace_id = @p_namespace_id
                AND d.idempotency_key = g.idempotency_key
                AND d.parent_job_id IS NULL
        )
)::TEXT, true);

UPDATE {{schema}}.jobs_state r
SET
    job_status_code = 10 /* JobStatus.Ready */,
    next_run_at_utc = now(),
    failure_count = 0,
    modified_at_utc = now(),
    version = r.version + 1
FROM json_to_recordset(@p_groups::json) AS g (ordinal INT4, job_id BIGINT, admit BOOLEAN)
INNER JOIN unnest(current_setting('acta.admit_schedule_firings_valid')::INT4[]) AS v (ordinal) ON v.ordinal = g.ordinal
WHERE r.job_id = g.job_id AND g.admit;

-- A per-occurrence firing is a fresh root: the schedule's input override (or the definition's stored default
-- input), priority, audit level, and optional tenant, keyed so the same occurrence is never admitted twice.
-- Ready at once.
INSERT INTO {{schema}}.jobs (
    job_kind_code, job_ref, idempotency_key, namespace_id, definition_id, schedule_id, tenant_id,
    input_format_id, input, event_recording_code, created_at_utc)
SELECT
    30 /* JobKind.Occurrence */, g.job_ref, g.idempotency_key, @p_namespace_id, js.definition_id, g.schedule_id, js.tenant_id,
    COALESCE(js.input_format_id, jd.default_input_format_id),
    CASE WHEN js.input_format_id IS NOT NULL THEN js.input ELSE jd.default_input END,
    jd.event_recording_code_effective, now()
FROM json_to_recordset(@p_groups::json)
    AS g (ordinal INT4, job_id BIGINT, schedule_id INT4, admit BOOLEAN, job_ref UUID, idempotency_key VARCHAR)
INNER JOIN unnest(current_setting('acta.admit_schedule_firings_valid')::INT4[]) AS v (ordinal) ON v.ordinal = g.ordinal
INNER JOIN {{schema}}.schedules js ON js.schedule_id = g.schedule_id
INNER JOIN {{schema}}.definitions jd ON jd.definition_id = js.definition_id
WHERE
    g.admit
    AND g.job_id IS NULL
    AND g.ordinal <> ALL (current_setting('acta.admit_schedule_firings_rooted')::INT4[])
ORDER BY g.ordinal;

INSERT INTO {{schema}}.jobs_state (
    job_id, namespace_id, lane_id, job_status_code, job_priority_code, next_run_at_utc,
    execution_number, failure_count, retention_until_utc, modified_at_utc, version)
SELECT
    j.job_id, j.namespace_id, NULL, 10 /* JobStatus.Ready */, jd.job_priority_code_effective, now(),
    0, 0, NULL, now(), 0
FROM json_to_recordset(@p_groups::json) AS g (ordinal INT4, job_id BIGINT, admit BOOLEAN, job_ref UUID)
INNER JOIN unnest(current_setting('acta.admit_schedule_firings_valid')::INT4[]) AS v (ordinal) ON v.ordinal = g.ordinal
INNER JOIN {{schema}}.jobs j ON j.job_ref = g.job_ref
INNER JOIN {{schema}}.definitions jd ON jd.definition_id = j.definition_id
WHERE
    g.admit
    AND g.job_id IS NULL
    AND g.ordinal <> ALL (current_setting('acta.admit_schedule_firings_rooted')::INT4[]);

-- The envelope: on a slot it replaces the settled one of the previous firing, since a Pending one never exists
-- on an Idle slot; on a root it is the first.
INSERT INTO {{schema}}.checkpoints (
    job_id, checkpoint_kind_code, checkpoint_name, checkpoint_status_code,
    value_format_id, value, execution_number, created_at_utc, modified_at_utc, version)
SELECT
    COALESCE(g.job_id, root.job_id), 60 /* CheckpointKind.Firing */, 'sys.firing', 10 /* CheckpointStatus.Pending */,
    1 /* JobPayloadFormat.Json */, convert_to(g.envelope, 'UTF8'), NULL, now(), now(), 0
FROM json_to_recordset(@p_groups::json) AS g (ordinal INT4, job_id BIGINT, admit BOOLEAN, envelope TEXT, job_ref UUID)
INNER JOIN unnest(current_setting('acta.admit_schedule_firings_valid')::INT4[]) AS v (ordinal) ON v.ordinal = g.ordinal
LEFT JOIN {{schema}}.jobs root ON root.job_ref = g.job_ref
WHERE g.admit AND g.ordinal <> ALL (current_setting('acta.admit_schedule_firings_rooted')::INT4[])
ON CONFLICT (job_id, checkpoint_kind_code, checkpoint_name) DO UPDATE SET
    checkpoint_status_code = EXCLUDED.checkpoint_status_code,
    value_format_id = EXCLUDED.value_format_id,
    value = EXCLUDED.value,
    execution_number = NULL,
    modified_at_utc = now(),
    version = {{schema}}.checkpoints.version + 1;

-- The cursors move, and an admitted root is charged to its schedule. A check-only row writes nothing.
UPDATE {{schema}}.schedules_state st
SET
    next_occurrence_at_utc = a.next_occurrence_at_utc,
    next_evaluation_at_utc = a.next_evaluation_at_utc,
    evaluation_status_code = a.evaluation_status_code,
    outstanding_count = st.outstanding_count + CASE
        WHEN g.admit AND g.job_id IS NULL AND g.ordinal <> ALL (current_setting('acta.admit_schedule_firings_rooted')::INT4[])
            THEN 1
        ELSE 0
    END,
    modified_at_utc = now(),
    version = st.version + 1
FROM json_to_recordset(@p_rows::json) AS a (
    group_ordinal INT4, schedule_id INT4, next_occurrence_at_utc TIMESTAMPTZ, next_evaluation_at_utc TIMESTAMPTZ,
    evaluation_status_code SMALLINT, check_only BOOLEAN)
INNER JOIN unnest(current_setting('acta.admit_schedule_firings_valid')::INT4[]) AS v (ordinal) ON v.ordinal = a.group_ordinal
INNER JOIN json_to_recordset(@p_groups::json) AS g (ordinal INT4, job_id BIGINT, admit BOOLEAN) ON g.ordinal = a.group_ordinal
WHERE st.schedule_id = a.schedule_id AND NOT a.check_only;

-- A manual root moves no cursor; it is charged on its own.
UPDATE {{schema}}.schedules_state st
SET
    outstanding_count = st.outstanding_count + 1,
    modified_at_utc = now(),
    version = st.version + 1
FROM json_to_recordset(@p_groups::json) AS g (ordinal INT4, job_id BIGINT, schedule_id INT4, admit BOOLEAN)
INNER JOIN unnest(current_setting('acta.admit_schedule_firings_valid')::INT4[]) AS v (ordinal) ON v.ordinal = g.ordinal
WHERE
    st.schedule_id = g.schedule_id
    AND g.admit
    AND g.job_id IS NULL
    AND g.ordinal <> ALL (current_setting('acta.admit_schedule_firings_rooted')::INT4[])
    AND NOT EXISTS (
        SELECT 1
        FROM json_to_recordset(@p_rows::json) AS a (group_ordinal INT4, check_only BOOLEAN)
        WHERE a.group_ordinal = g.ordinal AND NOT a.check_only
    );

-- An elapsed timed pause ends here, the one place the admitter touches the schedules row.
UPDATE {{schema}}.schedules js
SET
    schedule_status_code = 10 /* ScheduleStatus.Active */,
    paused_until_utc = NULL,
    pause_message = NULL,
    modified_at_utc = now(),
    version = js.version + 1
FROM json_to_recordset(@p_rows::json) AS a (group_ordinal INT4, schedule_id INT4, pause_ended BOOLEAN)
INNER JOIN unnest(current_setting('acta.admit_schedule_firings_valid')::INT4[]) AS v (ordinal) ON v.ordinal = a.group_ordinal
WHERE js.schedule_id = a.schedule_id AND a.pause_ended AND js.schedule_status_code = 30 /* ScheduleStatus.Paused */;

-- An occurrence that expired unadmitted under the Pause action stops the schedule for an operator.
UPDATE {{schema}}.schedules js
SET
    schedule_status_code = 30 /* ScheduleStatus.Paused */,
    paused_until_utc = NULL,
    pause_message = 'Paused by the expiration policy: an occurrence expired unadmitted.',
    modified_at_utc = now(),
    version = js.version + 1
FROM json_to_recordset(@p_rows::json) AS a (group_ordinal INT4, schedule_id INT4, expire_paused BOOLEAN)
INNER JOIN unnest(current_setting('acta.admit_schedule_firings_valid')::INT4[]) AS v (ordinal) ON v.ordinal = a.group_ordinal
WHERE js.schedule_id = a.schedule_id AND a.expire_paused AND js.schedule_status_code = 10 /* ScheduleStatus.Active */;

/* Decision evidence: an expired or skipped range and an admission at Audit, and from ordinal 4 on, at every
   level, a pause that ends, an expiry pause, a manual trigger, a failing evaluation. A slot's decisions hang on
   the slot, a per-occurrence admission or trigger on its root, the rest on the definition. */
/* A schedule name is dotted kebab ASCII. */
WITH plan_rows AS (
    SELECT *
    FROM json_to_recordset(@p_rows::json) AS a (
        group_ordinal INT4, schedule_id INT4, schedule_name VARCHAR, pause_ended BOOLEAN, admitted_details TEXT,
        skipped_details TEXT, expired_details TEXT, evaluation_error VARCHAR, expire_paused BOOLEAN)
),
plan_groups AS (
    SELECT
        g.ordinal, g.job_id, g.schedule_id,
        g.admit AND g.ordinal <> ALL (current_setting('acta.admit_schedule_firings_rooted')::INT4[]) AS admit,
        g.job_ref, g.trigger_message, g.trigger_actor, g.trigger_details
    FROM json_to_recordset(@p_groups::json) AS g (
        ordinal INT4, job_id BIGINT, schedule_id INT4, admit BOOLEAN, job_ref UUID, trigger_message VARCHAR,
        trigger_actor VARCHAR, trigger_details TEXT)
)
INSERT INTO {{schema}}.events (
    event_code, created_at_utc, namespace_id,
    entity_code, entity_id,
    definition_id, tenant_id, lineage_root_job_id,
    execution_number,
    event_message, actor, details_format_id, details
)
SELECT
    k.event_code, now(), @p_namespace_id,
    CASE WHEN k.on_job IS NULL THEN 3 /* EntityKind.Definition */ ELSE 4 /* EntityKind.Job */ END,
    COALESCE(k.on_job, k.definition_id),
    k.definition_id, k.tenant_id, k.lineage_root_job_id,
    k.execution_number,
    k.event_message, k.actor, 1 /* JobPayloadFormat.Json */, convert_to(k.details, 'UTF8')
FROM (
    SELECT
        x.schedule_id, x.ord, x.event_code, x.details, x.event_message,
        CASE WHEN x.ord = 6 THEN g.trigger_actor END AS actor,
        CASE WHEN g.job_id IS NOT NULL THEN g.job_id WHEN x.ord IN (3, 6) THEN root.job_id END AS on_job,
        js.definition_id, COALESCE(j.tenant_id, js.tenant_id) AS tenant_id,
        COALESCE(j.lineage_root_job_id, j.job_id, root.job_id) AS lineage_root_job_id,
        COALESCE(r.execution_number, 0) AS execution_number,
        COALESCE(j.event_recording_code, jd.event_recording_code_effective) AS event_recording_code
    FROM (
        SELECT a.group_ordinal, a.schedule_id, 1 AS ord, 41 /* EventCode.ScheduleSkipped */ AS event_code, a.expired_details AS details, NULL::VARCHAR AS event_message
        FROM plan_rows a
        UNION ALL
        SELECT a.group_ordinal, a.schedule_id, 2, 41 /* EventCode.ScheduleSkipped */, a.skipped_details, NULL
        FROM plan_rows a
        UNION ALL
        -- A per-occurrence group that admits nothing records no admission.
        SELECT a.group_ordinal, a.schedule_id, 3, 33 /* EventCode.ScheduleAdmitted */, a.admitted_details, NULL
        FROM plan_rows a
        INNER JOIN plan_groups g ON g.ordinal = a.group_ordinal
        WHERE g.job_id IS NOT NULL OR g.admit
        UNION ALL
        SELECT a.group_ordinal, a.schedule_id, 4, 36 /* EventCode.SchedulePauseExpired */, '{"schedule":"' || a.schedule_name || '"}', NULL
        FROM plan_rows a
        WHERE a.pause_ended
        UNION ALL
        SELECT a.group_ordinal, a.schedule_id, 5, 37 /* EventCode.SchedulePaused */, '{"schedule":"' || a.schedule_name || '","reason":"expired"}', NULL
        FROM plan_rows a
        WHERE a.expire_paused
        UNION ALL
        SELECT g.ordinal, g.schedule_id, 6, 42 /* EventCode.ScheduleTriggered */, g.trigger_details, g.trigger_message
        FROM plan_groups g
        WHERE g.job_id IS NULL AND g.admit AND g.trigger_details IS NOT NULL
        UNION ALL
        SELECT a.group_ordinal, a.schedule_id, 7, 34 /* EventCode.ScheduleEvaluationFailed */, '{"schedule":"' || a.schedule_name || '"}', a.evaluation_error
        FROM plan_rows a
        WHERE a.evaluation_error IS NOT NULL
    ) x
    INNER JOIN unnest(current_setting('acta.admit_schedule_firings_valid')::INT4[]) AS v (ordinal) ON v.ordinal = x.group_ordinal
    INNER JOIN plan_groups g ON g.ordinal = x.group_ordinal
    INNER JOIN {{schema}}.schedules js ON js.schedule_id = x.schedule_id
    INNER JOIN {{schema}}.definitions jd ON jd.definition_id = js.definition_id
    LEFT JOIN {{schema}}.jobs j ON j.job_id = g.job_id
    LEFT JOIN {{schema}}.jobs_state r ON r.job_id = g.job_id
    LEFT JOIN {{schema}}.jobs root ON root.job_ref = g.job_ref
) k
WHERE (k.event_recording_code = 20 /* EventRecording.Audit */ OR k.ord >= 4) AND k.details IS NOT NULL
ORDER BY k.schedule_id, k.ord;

SELECT g.ordinal, (v.ordinal IS NOT NULL) AS applied
FROM json_to_recordset(@p_groups::json) AS g (ordinal INT4)
LEFT JOIN unnest(current_setting('acta.admit_schedule_firings_valid')::INT4[]) AS v (ordinal) ON v.ordinal = g.ordinal;
