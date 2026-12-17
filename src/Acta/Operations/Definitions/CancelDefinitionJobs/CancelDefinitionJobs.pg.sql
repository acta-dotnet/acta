/* One pass of a retire: the retired definition's parked jobs with the lowest ids after @p_after_job_id, at most
   @p_pass_size of them. A short slice ends the drain. */
/* One batch, one transaction; only the final SELECT selects a column. The pass size bounds every value the batch
   carries. */

-- The namespace's schedule lock, exclusive, as the retire takes it, before any row lock (docs/sql-internals.md,
-- "Schedule lock"): a pass releases schedule capacity, which a completion releases under the lock held shared.
SELECT
FROM {{schema}}.definitions jd, pg_advisory_xact_lock({{schedules_lock_key}}, jd.namespace_id) AS cancel_definition_jobs_lock
WHERE
    jd.definition_id = @p_definition_id
    AND jd.namespace_id = @p_namespace_id;

/* Read under the schedule lock, which every write of a definition takes, so a pass cancels nothing once a
   registration has made the definition Active again. */
/* The namespace filter lets the planner seek ix_jobs_namespace_created for small namespaces while the cursor
   bounds both primary keys for large ones. */
SELECT
FROM set_config('acta.cancel_definition_jobs_slice', ARRAY(
    SELECT j.job_id
    FROM {{schema}}.jobs j
    INNER JOIN {{schema}}.jobs_state r ON r.job_id = j.job_id
    WHERE
        j.namespace_id = @p_namespace_id
        AND j.definition_id = @p_definition_id
        AND j.job_id > @p_after_job_id
        AND r.job_id > @p_after_job_id
        AND j.job_kind_code <> 20 /* JobKind.Permanent */
        AND r.job_status_code IN (
            10 /* JobStatus.Ready */, 15 /* JobStatus.Blocked */, 20 /* JobStatus.Suspended */, 30 /* JobStatus.Paused */, 40 /* JobStatus.Idle */
        )
        AND EXISTS (
            SELECT 1
            FROM {{schema}}.definitions jd
            WHERE
                jd.definition_id = @p_definition_id
                AND jd.namespace_id = @p_namespace_id
                AND jd.definition_status_code = 240 /* DefinitionStatus.Retired */
        )
    ORDER BY j.job_id
    LIMIT @p_pass_size
)::text, true);

/* The slice's lanes, locked in id order before any job row (docs/sql-internals.md, "Lane lock order"). */
/* They are written back as locked (same doc, "A read after a lock"). lane_id never changes, so the unlocked read
   that finds them is safe. */
WITH cancel_definition_jobs_lock AS (
    SELECT l.lane_id
    FROM unnest(ARRAY(
        SELECT DISTINCT r.lane_id
        FROM {{schema}}.jobs_state r
        WHERE r.job_id = ANY (current_setting('acta.cancel_definition_jobs_slice')::BIGINT[]) AND r.lane_id IS NOT NULL
        ORDER BY r.lane_id
    )) AS k (lane_id)
    CROSS JOIN LATERAL (
        SELECT l.lane_id
        FROM {{schema}}.lanes l
        WHERE l.lane_id = k.lane_id
        FOR UPDATE OF l
    ) l
)
UPDATE {{schema}}.lanes l
SET last_position = l.last_position
FROM cancel_definition_jobs_lock k
WHERE l.lane_id = k.lane_id;

/* The slice's jobs still parked; Blocked is parked too, and an in-flight attempt is left to finish. */
/* The cancelled jobs travel to the answer. */
WITH parked AS (
    SELECT
        j.job_id,
        j.parent_job_id,
        j.job_ref,
        j.namespace_id,
        j.tenant_id,
        j.definition_id,
        j.event_recording_code,
        COALESCE(j.lineage_root_job_id, j.job_id) AS lineage_root_job_id,
        r.execution_number
    -- Locked here, in the slice's id order, so the execution_number each event records is the one the sweep below cancels.
    FROM unnest(current_setting('acta.cancel_definition_jobs_slice')::BIGINT[]) AS k (job_id)
    CROSS JOIN LATERAL (
        SELECT r.job_id, r.execution_number
        FROM {{schema}}.jobs_state r
        WHERE
            r.job_id = k.job_id
            AND r.job_status_code IN (
                10 /* JobStatus.Ready */, 15 /* JobStatus.Blocked */, 20 /* JobStatus.Suspended */, 30 /* JobStatus.Paused */, 40 /* JobStatus.Idle */
            )
        FOR UPDATE OF r
    ) r
    CROSS JOIN LATERAL (
        SELECT
            j.job_id, j.parent_job_id, j.job_ref, j.namespace_id, j.tenant_id, j.definition_id, j.event_recording_code, j.lineage_root_job_id
        FROM {{schema}}.jobs j
        WHERE j.job_id = r.job_id
        OFFSET 0
    ) j
),
swept AS (
    UPDATE {{schema}}.jobs_state r
    SET
        job_status_code = 220 /* JobStatus.Cancelled */,
        next_run_at_utc = NULL,
        leased_by_worker_id = NULL,
        lease_expires_at_utc = NULL,
        retention_until_utc = now() + jd.retention_seconds_effective * INTERVAL '1 second',
        modified_at_utc = now(),
        version = r.version + 1
    FROM parked p
    INNER JOIN {{schema}}.definitions jd ON jd.definition_id = p.definition_id
    WHERE
        r.job_id = p.job_id
        AND r.job_status_code IN (
            10 /* JobStatus.Ready */, 15 /* JobStatus.Blocked */, 20 /* JobStatus.Suspended */, 30 /* JobStatus.Paused */, 40 /* JobStatus.Idle */
        )
    RETURNING r.job_id
),
-- A cancelled charged root's outstanding firing settles with it.
settled AS (
    UPDATE {{schema}}.checkpoints cp
    SET
        checkpoint_status_code = 220 /* CheckpointStatus.Cancelled */,
        execution_number = NULL,
        modified_at_utc = now(),
        version = cp.version + 1
    FROM swept sw
    WHERE
        cp.job_id = sw.job_id
        AND cp.checkpoint_kind_code = 60 /* CheckpointKind.Firing */
        AND cp.checkpoint_name = 'sys.firing'
        AND cp.checkpoint_status_code = 10 /* CheckpointStatus.Pending */
    RETURNING cp.job_id
),
/* Each envelope settled above releases its schedule's capacity. The retire exhausted the schedule, so no
   admission waits for the release. */
/* One write per state row. */
released AS (
    UPDATE {{schema}}.schedules_state st
    SET
        outstanding_count = st.outstanding_count - c.settled,
        modified_at_utc = now(),
        version = st.version + 1
    FROM (
        SELECT j.schedule_id, COUNT(*) AS settled
        FROM settled x
        INNER JOIN {{schema}}.jobs j ON j.job_id = x.job_id
        WHERE j.schedule_id IS NOT NULL
        GROUP BY j.schedule_id
    ) c
    WHERE st.schedule_id = c.schedule_id
    RETURNING 1
),
cancel_events AS (
    INSERT INTO {{schema}}.events (
        event_code,
        created_at_utc,
        namespace_id,
        entity_code,
        entity_id,
        definition_id,
        tenant_id,
        lineage_root_job_id,
        execution_number,
        event_message,
        actor,
        details_format_id,
        details)
    SELECT
        8 /* EventCode.JobCancelled */,
        now(),
        p.namespace_id,
        4 /* EntityKind.Job */,
        p.job_id,
        p.definition_id,
        p.tenant_id,
        p.lineage_root_job_id,
        p.execution_number,
        @p_event_message,
        @p_actor,
        @p_details_format_id,
        @p_details
    FROM parked p
    INNER JOIN swept s ON s.job_id = p.job_id
    WHERE p.event_recording_code = 20 /* EventRecording.Audit */
    RETURNING 1
)
SELECT
FROM set_config('acta.cancel_definition_jobs_cancelled', COALESCE((
    SELECT json_agg(c)::text
    FROM (
        SELECT p.job_id, p.parent_job_id, p.job_ref
        FROM parked p
        INNER JOIN swept s ON s.job_id = p.job_id
    ) c
), '[]'), true);

-- Once the slice's parked jobs are cancelled, each of its lanes hands on to its first unfinished member by
-- position if that member is Blocked and no member runs. A member of the retired definition handed on here is
-- cancelled by a later pass, or by a claim once its worker has heard of the retire.
WITH promoted AS (
    UPDATE {{schema}}.jobs_state pr
    SET
        job_status_code = 10 /* JobStatus.Ready */,
        next_run_at_utc = GREATEST(pr.next_run_at_utc, now()),
        modified_at_utc = now(),
        version = pr.version + 1
    WHERE
        pr.job_status_code = 15 /* JobStatus.Blocked */
        AND NOT EXISTS (
            SELECT 1
            FROM {{schema}}.jobs_state o
            WHERE
                o.lane_id = pr.lane_id
                AND o.lane_id IS NOT NULL
                AND o.job_status_code IN (
                    10 /* JobStatus.Ready */, 20 /* JobStatus.Suspended */,
                    50 /* JobStatus.Executing */
                )
        )
        AND pr.job_id IN (
            SELECT (
                SELECT m.job_id
                FROM {{schema}}.jobs_state m
                WHERE
                    m.lane_id = rl.lane_id
                    AND m.lane_id IS NOT NULL
                    AND m.job_status_code IN (
                        10 /* JobStatus.Ready */, 15 /* JobStatus.Blocked */, 20 /* JobStatus.Suspended */,
                        30 /* JobStatus.Paused */, 50 /* JobStatus.Executing */
                    )
                ORDER BY m.lane_position
                LIMIT 1
            )
            FROM (
                SELECT DISTINCT r.lane_id
                FROM {{schema}}.jobs_state r
                WHERE r.job_id = ANY (current_setting('acta.cancel_definition_jobs_slice')::BIGINT[]) AND r.lane_id IS NOT NULL
            ) rl
        )
    RETURNING 1
)
SELECT
FROM set_config('acta.cancel_definition_jobs_promoted', (EXISTS (SELECT 1 FROM promoted))::text, true);

SELECT
    (
        SELECT CASE WHEN count(*) = @p_pass_size THEN MAX(s.job_id) END
        FROM unnest(current_setting('acta.cancel_definition_jobs_slice')::BIGINT[]) AS s (job_id)
    ) AS next_after_job_id,
    c.job_id,
    c.parent_job_id,
    c.job_ref,
    current_setting('acta.cancel_definition_jobs_promoted')::BOOLEAN AS lane_promoted
FROM (SELECT 1) one
LEFT JOIN json_to_recordset(current_setting('acta.cancel_definition_jobs_cancelled')::json) AS c (
    job_id BIGINT, parent_job_id BIGINT, job_ref UUID) ON true;
