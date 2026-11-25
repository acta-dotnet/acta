-- Park admission for the sys.outbox operator inbox: insert when the checkpoint is free, supersede when the
-- pending command has outlived the worker-dead window and is still the unplanned one the park read, reject otherwise.
SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @entry_trancount INT = @@TRANCOUNT;
BEGIN TRY
    IF @entry_trancount = 0
        BEGIN TRANSACTION;

    DECLARE @now DATETIME2(7) = SYSUTCDATETIME();
    DECLARE @modified DATETIME2(7), @replaceable BIT;

    -- The checkpoint's own lock, as wait_job_signal names it (docs/sql-internals.md, "Step, checkpoint and rate locks").
    DECLARE @checkpoint_lock NVARCHAR(255) = CONCAT(N'{{schema}}.checkpoint:', @p_job_id, N':20:', @p_checkpoint_name);
    DECLARE @checkpoint_lock_result INT;
    -- Positional: resource, mode, owner, timeout (-1 waits like any lock).
    EXEC @checkpoint_lock_result = sp_getapplock @checkpoint_lock, 'Exclusive', 'Transaction', -1;
    IF @checkpoint_lock_result < 0
        THROW 51205, 'ACTA:CHECKPOINT_LOCK:The checkpoint lock was not granted (deadlock victim or cancelled).', 1;

    SELECT @modified = modified_at_utc, @replaceable = CASE WHEN value = @p_replaceable_value THEN 1 ELSE 0 END
    FROM {{schema}}.checkpoints WITH (UPDLOCK)
    WHERE job_id = @p_job_id AND checkpoint_kind_code = 20 /* CheckpointKindCode.Signal */ AND checkpoint_name = @p_checkpoint_name;

    IF @modified IS NULL
        INSERT INTO {{schema}}.checkpoints (
            job_id, checkpoint_kind_code, checkpoint_name, checkpoint_status_code, value_format_id, value,
            execution_number, created_at_utc, modified_at_utc, version
        )
        VALUES (
            @p_job_id, 20 /* CheckpointKindCode.Signal */, @p_checkpoint_name, 110 /* CheckpointStatusCode.Set */,
            @p_value_format_id, @p_value, NULL, @now, @now, 0
        );
    ELSE IF @modified <= @p_stale_before_utc AND @replaceable = 1
        UPDATE {{schema}}.checkpoints
        SET
            checkpoint_status_code = 110 /* CheckpointStatusCode.Set */,
            value_format_id = @p_value_format_id,
            value = @p_value,
            execution_number = NULL,
            modified_at_utc = @now,
            version = version + 1
        WHERE job_id = @p_job_id AND checkpoint_kind_code = 20 /* CheckpointKindCode.Signal */ AND checkpoint_name = @p_checkpoint_name;

    /* The minted command id inside @p_value makes the payload unique, so value equality is the
       "my write landed" test; a losing park reads the incumbent's park instant as the rejection age. */
    SELECT
        CAST(CASE WHEN c.value = @p_value THEN 1 /* ControlAction.Applied */ ELSE 3 /* ControlAction.Rejected */ END AS SMALLINT)
            AS action,
        c.modified_at_utc AS pending_since_utc
    FROM {{schema}}.checkpoints c
    WHERE c.job_id = @p_job_id AND c.checkpoint_kind_code = 20 /* CheckpointKindCode.Signal */ AND c.checkpoint_name = @p_checkpoint_name;

    IF @entry_trancount = 0
        COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF @entry_trancount = 0 AND XACT_STATE() <> 0
        ROLLBACK TRANSACTION;
    THROW;
END CATCH;
