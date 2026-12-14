-- One keyset page of the job's slots by kind, then name. The scheduler's firing envelope, read by the job detail's
-- firing view, and the job's reset count are engine state, not handler slots.
SELECT
    c.checkpoint_kind_code AS kind,
    c.checkpoint_name,
    c.checkpoint_status_code AS status,
    c.due_at_utc,
    c.value_format_id,
    octet_length(c.value) AS value_byte_length,
    c.created_at_utc,
    c.modified_at_utc,
    c.execution_number
FROM {{schema}}.checkpoints c
WHERE
    c.job_id = @p_job_id
    AND c.checkpoint_kind_code NOT IN (60 /* CheckpointKindCode.Firing */, 70 /* CheckpointKindCode.Reset */)
    AND (
        @p_cursor_kind IS NULL
        OR c.checkpoint_kind_code > @p_cursor_kind
        OR (c.checkpoint_kind_code = @p_cursor_kind AND c.checkpoint_name > @p_cursor_checkpoint_name)
    )
ORDER BY c.checkpoint_kind_code, c.checkpoint_name
LIMIT @p_take;

SELECT CASE WHEN @p_include_total IS NOT NULL THEN (
    SELECT COUNT(*)
    FROM {{schema}}.checkpoints c
    WHERE
        c.job_id = @p_job_id
        AND c.checkpoint_kind_code NOT IN (60 /* CheckpointKindCode.Firing */, 70 /* CheckpointKindCode.Reset */)
) END;
