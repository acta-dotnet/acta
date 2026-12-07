-- One statement: the jobs_state row is locked first, only while the attempt holds it (docs/sql-internals.md, "Execution
-- fence"), and written back (same doc, "A read after a lock"); every delete reads that locked target, an audited definition
-- records the reset, and the locked count answers. The job's own handler asked for the reset, so the job's ref is the actor.
WITH target AS (
    SELECT
        r.job_id, r.execution_number, j.namespace_id, COALESCE(j.lineage_root_job_id, j.job_id) AS lineage_root_job_id, j.definition_id, j.tenant_id,
        j.event_recording_code, j.job_ref
    FROM {{schema}}.jobs_state r
    JOIN {{schema}}.jobs j ON j.job_id = r.job_id
    WHERE
        r.job_id = @p_job_id
        AND r.job_status_code = 50 /* JobStatusCode.Executing */
        AND r.execution_number = @p_execution_number
        AND r.leased_by_worker_id IS NOT DISTINCT FROM @p_leased_by_worker_id
    FOR UPDATE OF r
),
written AS (
    UPDATE {{schema}}.jobs_state r
    SET failure_count = r.failure_count
    FROM target t
    WHERE r.job_id = t.job_id
    RETURNING 1
),
cleared_checkpoints AS (
    -- The scheduler's firing envelope is not the handler's state and stays. A checkpoint another transaction holds is
    -- passed (docs/sql-internals.md, "Step, checkpoint and rate locks"): its write lands after the reset.
    DELETE FROM {{schema}}.checkpoints c
    USING (
        SELECT k.job_id, k.checkpoint_kind_code, k.checkpoint_name
        FROM {{schema}}.checkpoints k
        WHERE k.job_id IN (SELECT t.job_id FROM target t) AND k.checkpoint_kind_code <> 60 /* CheckpointKindCode.Firing */
        FOR UPDATE SKIP LOCKED
    ) free
    WHERE
        c.job_id = free.job_id
        AND c.checkpoint_kind_code = free.checkpoint_kind_code
        AND c.checkpoint_name = free.checkpoint_name
    RETURNING 1
),
cleared_steps AS (
    DELETE FROM {{schema}}.steps WHERE job_id IN (SELECT t.job_id FROM target t)
    RETURNING 1
),
recorded AS (
    INSERT INTO {{schema}}.events (
        event_code, created_at_utc, namespace_id,
        entity_code, entity_id,
        definition_id, tenant_id, lineage_root_job_id,
        execution_number,
        actor
    )
    SELECT
        25 /* EventCode.JobStateReset */, now(), t.namespace_id,
        4 /* EntityCode.Job */, t.job_id,
        t.definition_id, t.tenant_id, t.lineage_root_job_id,
        t.execution_number,
        'job_' || replace(t.job_ref::text, '-', '')
    FROM target t
    WHERE t.event_recording_code = 20 /* EventRecordingCode.Audit */
    RETURNING 1
)
SELECT count(*)::INT4 AS applied FROM target;
