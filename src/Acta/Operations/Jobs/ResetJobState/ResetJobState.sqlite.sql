/* SQLite runs one writer, so no completion is open beside the reset: no checkpoint lock is taken first and no late
   signal is looked for. */
-- The reset clears nothing unless the attempt still holds the job's row (docs/sql-internals.md, "Execution
-- fence").
SELECT ACTA_ERROR('ACTA:EXECUTION_FENCED:reset_job_state: the job is no longer executing this attempt.')
WHERE NOT EXISTS (
    SELECT 1
    FROM {{schema}}.jobs_state r
    WHERE
        r.job_id = @p_job_id
        AND r.job_status_code = 50 /* JobStatus.Executing */
        AND r.execution_number = @p_execution_number
        AND r.leased_by_worker_id = @p_leased_by_worker_id
);

-- The scheduler's firing envelope and the reset count are not the handler's state and stay.
DELETE FROM {{schema}}.checkpoints
WHERE
    job_id = @p_job_id
    AND checkpoint_kind_code NOT IN (60 /* CheckpointKind.Firing */, 70 /* CheckpointKind.Reset */);
DELETE FROM {{schema}}.steps
WHERE job_id = @p_job_id;

-- The reset is counted on the job's reset record, whose version is the count a step is recorded under.
INSERT INTO {{schema}}.checkpoints (
    job_id, checkpoint_kind_code, checkpoint_name,
    value_format_id, execution_number,
    created_at_utc, modified_at_utc, version
)
VALUES (
    @p_job_id, 70 /* CheckpointKind.Reset */, 'sys.reset',
    0 /* JobPayloadFormat.None */, @p_execution_number,
    {{now}}, {{now}}, 1
)
ON CONFLICT (job_id, checkpoint_kind_code, checkpoint_name) DO UPDATE SET
    execution_number = excluded.execution_number,
    modified_at_utc = {{now}},
    version = {{schema}}_checkpoints.version + 1;

-- The job's own handler asked for the reset, so the job's ref is the actor.
INSERT INTO {{schema}}.events (
    event_code, created_at_utc, namespace_id,
    entity_code, entity_id,
    definition_id, tenant_id, lineage_root_job_id,
    execution_number,
    actor
)
SELECT
    24 /* EventCode.JobStateReset */,
    {{now}},
    j.namespace_id,
    4 /* EntityKind.Job */,
    j.job_id,
    j.definition_id,
    j.tenant_id,
    COALESCE(j.lineage_root_job_id, j.job_id),
    r.execution_number,
    'job_' || replace(j.job_ref, '-', '')
FROM {{schema}}.jobs j
JOIN {{schema}}.jobs_state r ON r.job_id = j.job_id
WHERE
    j.job_id = @p_job_id
    AND j.event_recording_code = 20 /* EventRecording.Audit */;

SELECT c.version AS reset_count
FROM {{schema}}.checkpoints c
WHERE c.job_id = @p_job_id AND c.checkpoint_kind_code = 70 /* CheckpointKind.Reset */ AND c.checkpoint_name = 'sys.reset';
