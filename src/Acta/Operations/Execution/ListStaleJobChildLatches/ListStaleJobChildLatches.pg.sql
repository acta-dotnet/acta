-- The latch's name carries its child's ref, which finds the child through ux_jobs_ref.
-- The parent's namespace comes from its state row, so no parent's jobs row is read.
-- A PostgreSQL read waits on no row lock, so nothing is skipped and the plan is left to the planner.
SELECT
    js.job_id AS parent_job_id,
    l.child_job_ref,
    cr.job_status_code AS child_status
FROM {{schema}}.checkpoints js
CROSS JOIN LATERAL (SELECT substring(js.checkpoint_name FROM '^sys\.child\.([0-9a-f]{32})$')::uuid AS child_job_ref) l
INNER JOIN {{schema}}.jobs_state pr ON pr.job_id = js.job_id AND pr.namespace_id = @p_namespace_id
LEFT JOIN {{schema}}.jobs c ON c.job_ref = l.child_job_ref
LEFT JOIN {{schema}}.jobs_state cr ON cr.job_id = c.job_id
WHERE
    js.checkpoint_kind_code = 50 /* CheckpointKind.Child */
    AND l.child_job_ref IS NOT NULL
    AND js.checkpoint_status_code = 10 /* CheckpointStatus.Pending */
    -- A terminal parent waits on nothing, and a job that is not the parent's child never raises the latch.
    AND pr.job_status_code NOT IN (100 /* JobStatus.Succeeded */, 200 /* JobStatus.Failed */, 220 /* JobStatus.Cancelled */)
    AND (
        c.job_id IS NULL
        OR (
            c.parent_job_id = js.job_id
            AND cr.job_status_code IN (100 /* JobStatus.Succeeded */, 200 /* JobStatus.Failed */, 220 /* JobStatus.Cancelled */)
        )
    );
