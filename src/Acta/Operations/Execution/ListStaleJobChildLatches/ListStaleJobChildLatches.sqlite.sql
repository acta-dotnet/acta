/* The latch's name carries its child's ref, which finds the child through ux_jobs_ref. */
/* The ref is compared in the dashed form job_ref stores. */
/* The parent's namespace comes from its state row, so no parent's jobs row is read. */
/* A SQLite read waits on no writer, so nothing is skipped and the plan is left to the planner. */
SELECT
    js.job_id AS parent_job_id,
    js.child_job_ref,
    cr.job_status_code AS child_status
FROM (
    SELECT
        l.job_id,
        substr(l.checkpoint_name, 11, 8) || '-' || substr(l.checkpoint_name, 19, 4) || '-' || substr(l.checkpoint_name, 23, 4) || '-'
        || substr(l.checkpoint_name, 27, 4) || '-' || substr(l.checkpoint_name, 31) AS child_job_ref
    FROM {{schema}}.checkpoints l
    WHERE
        l.checkpoint_kind_code = 50 /* CheckpointKind.Child */
        AND l.checkpoint_status_code = 10 /* CheckpointStatus.Pending */
        AND l.checkpoint_name GLOB 'sys.child.' || replace('xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx', 'x', '[0-9a-f]')
) js
INNER JOIN {{schema}}.jobs_state pr ON pr.job_id = js.job_id AND pr.namespace_id = @p_namespace_id
LEFT JOIN {{schema}}.jobs c ON c.job_ref = js.child_job_ref
LEFT JOIN {{schema}}.jobs_state cr ON cr.job_id = c.job_id
WHERE
    -- A terminal parent waits on nothing, and a job that is not the parent's child never raises the latch.
    pr.job_status_code NOT IN (100 /* JobStatus.Succeeded */, 200 /* JobStatus.Failed */, 220 /* JobStatus.Cancelled */)
    AND (
        c.job_id IS NULL
        OR (
            c.parent_job_id = js.job_id
            AND cr.job_status_code IN (100 /* JobStatus.Succeeded */, 200 /* JobStatus.Failed */, 220 /* JobStatus.Cancelled */)
        )
    );
