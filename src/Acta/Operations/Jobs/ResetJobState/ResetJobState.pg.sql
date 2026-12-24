/* PostgreSQL takes no checkpoint lock first and looks for no late signal: its completion reads the checkpoint an
   attempt awaited only while that attempt still holds the job's row, so none sent for an attempt the job has left holds
   one. */
/* The reset clears nothing unless the attempt still holds the job's row (docs/sql-internals.md, "Execution
   fence"). */
/* One batch, one transaction; only the last statement answers a row, and none when the attempt lost the job. The
   row is locked first and written back ("A read after a lock"), so the statements after it read what an earlier
   holder of the row committed. */
WITH reset_job_state_lock AS (
    SELECT r.job_id
    FROM {{schema}}.jobs_state r
    WHERE
        r.job_id = @p_job_id
        AND r.job_status_code = 50 /* JobStatus.Executing */
        AND r.execution_number = @p_execution_number
        AND r.leased_by_worker_id IS NOT DISTINCT FROM @p_leased_by_worker_id
    FOR UPDATE
)
UPDATE {{schema}}.jobs_state r
SET failure_count = r.failure_count
FROM reset_job_state_lock k
WHERE r.job_id = k.job_id;

-- Every delete reads the locked target.
WITH target AS (
    SELECT
        r.job_id, r.execution_number, j.namespace_id, COALESCE(j.lineage_root_job_id, j.job_id) AS lineage_root_job_id, j.definition_id, j.tenant_id,
        j.event_recording_code, j.job_ref
    FROM {{schema}}.jobs_state r
    JOIN {{schema}}.jobs j ON j.job_id = r.job_id
    WHERE
        r.job_id = @p_job_id
        AND r.job_status_code = 50 /* JobStatus.Executing */
        AND r.execution_number = @p_execution_number
        AND r.leased_by_worker_id IS NOT DISTINCT FROM @p_leased_by_worker_id
),
cleared_checkpoints AS (
    /* The scheduler's firing envelope and the reset count are not the handler's state and stay. */
    /* A checkpoint another transaction holds is passed (docs/sql-internals.md, "Step, checkpoint and rate locks"):
       it stays as that transaction leaves it. */
    DELETE FROM {{schema}}.checkpoints c
    USING (
        SELECT k.job_id, k.checkpoint_kind_code, k.checkpoint_name
        FROM {{schema}}.checkpoints k
        WHERE
            k.job_id IN (SELECT t.job_id FROM target t)
            AND k.checkpoint_kind_code NOT IN (60 /* CheckpointKind.Firing */, 70 /* CheckpointKind.Reset */)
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
)
SELECT FROM target;

/* The reset is counted on the job's reset record, whose version is the count a step is recorded under. */
/* A statement of its own: CockroachDB writes a table once per statement, and the delete above wrote checkpoints. */
WITH target AS (
    SELECT
        r.job_id, r.execution_number, j.namespace_id, COALESCE(j.lineage_root_job_id, j.job_id) AS lineage_root_job_id, j.definition_id, j.tenant_id,
        j.event_recording_code, j.job_ref
    FROM {{schema}}.jobs_state r
    JOIN {{schema}}.jobs j ON j.job_id = r.job_id
    WHERE
        r.job_id = @p_job_id
        AND r.job_status_code = 50 /* JobStatus.Executing */
        AND r.execution_number = @p_execution_number
        AND r.leased_by_worker_id IS NOT DISTINCT FROM @p_leased_by_worker_id
),
counted AS (
    INSERT INTO {{schema}}.checkpoints (
        job_id, checkpoint_kind_code, checkpoint_name,
        value_format_id, execution_number,
        created_at_utc, modified_at_utc, version
    )
    SELECT
        t.job_id, 70 /* CheckpointKind.Reset */, 'sys.reset',
        0 /* JobPayloadFormat.None */, t.execution_number,
        now(), now(), 1
    FROM target t
    ON CONFLICT (job_id, checkpoint_kind_code, checkpoint_name) DO UPDATE SET
        execution_number = EXCLUDED.execution_number,
        modified_at_utc = now(),
        version = {{schema}}.checkpoints.version + 1
    RETURNING version
),
-- The job's own handler asked for the reset, so the job's ref is the actor.
recorded AS (
    INSERT INTO {{schema}}.events (
        event_code, created_at_utc, namespace_id,
        entity_code, entity_id,
        definition_id, tenant_id, lineage_root_job_id,
        execution_number,
        actor
    )
    SELECT
        24 /* EventCode.JobStateReset */, now(), t.namespace_id,
        4 /* EntityKind.Job */, t.job_id,
        t.definition_id, t.tenant_id, t.lineage_root_job_id,
        t.execution_number,
        'job_' || replace(t.job_ref::text, '-', '')
    FROM target t
    WHERE t.event_recording_code = 20 /* EventRecording.Audit */
    RETURNING 1
)
SELECT c.version AS reset_count FROM counted c;
