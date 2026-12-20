/* The latch's name carries its child's ref, which finds the child through ux_jobs_ref. */
/* A latch, parent state, or child state another transaction holds is skipped and waits for the next pass. The
   child's jobs row is never skipped: a skipped child would read as gone, and its latch would be released as
   Failed. */
/* The parent's namespace comes from its state row, so no parent's jobs row is read. */
/* The read starts from the pending latches and seeks every other row by its key. A plan that ranged over a
   namespace's jobs would wait on the row of an enqueue still open, with read committed snapshot off. */
SELECT
    js.job_id AS parent_job_id,
    l.child_job_ref,
    cr.job_status_code AS child_status
FROM {{schema}}.checkpoints js WITH (READCOMMITTEDLOCK, READPAST, ROWLOCK, INDEX (ix_checkpoints_pending_latches))
CROSS APPLY (
    SELECT
        TRY_CAST(
            SUBSTRING(js.checkpoint_name, 11, 8) + '-' + SUBSTRING(js.checkpoint_name, 19, 4) + '-' + SUBSTRING(js.checkpoint_name, 23, 4)
            + '-' + SUBSTRING(js.checkpoint_name, 27, 4) + '-' + SUBSTRING(js.checkpoint_name, 31, 12) AS UNIQUEIDENTIFIER
        ) AS child_job_ref
) l
INNER JOIN {{schema}}.jobs_state pr WITH (INDEX (pk_jobs_state), FORCESEEK, READCOMMITTEDLOCK, READPAST)
    ON pr.job_id = js.job_id AND pr.namespace_id = @p_namespace_id
LEFT JOIN {{schema}}.jobs c WITH (FORCESEEK (ux_jobs_ref (job_ref))) ON c.job_ref = l.child_job_ref
LEFT JOIN {{schema}}.jobs_state cr WITH (INDEX (pk_jobs_state), FORCESEEK, READCOMMITTEDLOCK, READPAST) ON cr.job_id = c.job_id
WHERE
    js.checkpoint_kind_code = 50 /* CheckpointKind.Child */
    AND js.checkpoint_name LIKE 'sys.child.' + REPLICATE('[0-9a-f]', 32)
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
