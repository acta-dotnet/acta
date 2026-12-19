/* Park admission for the sys.outbox operator inbox: insert when the slot is free, supersede when the pending
   command has outlived the worker-dead window and is still the unplanned one the park read, reject otherwise. */
/* One batch, one implicit transaction; only the final SELECT returns rows. */
INSERT INTO {{schema}}.checkpoints (
    job_id, checkpoint_kind_code, checkpoint_name, checkpoint_status_code, value_format_id, value,
    execution_number, created_at_utc, modified_at_utc, version
)
VALUES (
    @p_job_id,
    20 /* CheckpointKind.Signal */,
    @p_checkpoint_name,
    110 /* CheckpointStatus.Set */,
    @p_value_format_id,
    @p_value,
    NULL,
    now(),
    now(),
    0
)
ON CONFLICT (job_id, checkpoint_kind_code, checkpoint_name) DO UPDATE SET
    value_format_id = EXCLUDED.value_format_id,
    value = EXCLUDED.value,
    checkpoint_status_code = 110 /* CheckpointStatus.Set */,
    execution_number = NULL,
    modified_at_utc = now(),
    version = checkpoints.version + 1
WHERE checkpoints.modified_at_utc <= @p_stale_before_utc AND checkpoints.value = @p_replaceable_value;

-- The minted command id inside @p_value makes the payload unique, so value equality is the "my write landed"
-- test; a losing park reads the incumbent's park instant as the rejection age.
SELECT
    (CASE WHEN c.value = @p_value THEN 1 /* ControlAction.Applied */ ELSE 3 /* ControlAction.Rejected */ END)::SMALLINT AS action,
    c.modified_at_utc AS pending_since_utc
FROM {{schema}}.checkpoints c
WHERE c.job_id = @p_job_id AND c.checkpoint_kind_code = 20 /* CheckpointKind.Signal */ AND c.checkpoint_name = @p_checkpoint_name;
