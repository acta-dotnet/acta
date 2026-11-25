CREATE OR ALTER PROCEDURE {{schema}}.access_job_checkpoint
    @p_action SMALLINT,
    @p_job_id BIGINT,
    @p_execution_number BIGINT,
    @p_leased_by_worker_id INT,
    @p_checkpoint_kind_code TINYINT,
    @p_checkpoint_name VARCHAR(128),
    @p_value_format_id TINYINT,
    @p_value VARBINARY(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @entry_trancount INT = @@TRANCOUNT;
    BEGIN TRY
        IF @entry_trancount = 0
            BEGIN TRANSACTION;

        IF
            @p_action IN (10 /* AccessJobCheckpointAction.Set */, 30 /* AccessJobCheckpointAction.GetOrSet */)
            AND (@p_value_format_id = 0 /* JobPayloadFormat.None */ OR @p_value IS NULL)
            THROW 50002, 'Variable payload must use a non-zero format id and non-NULL value.', 1;

        -- The checkpoint's own lock serializes the writers of one checkpoint to commit (docs/sql-internals.md,
        -- "Step, checkpoint and rate locks"); every statement that may insert a checkpoint takes it under the same name.
        IF @p_action IN (10 /* AccessJobCheckpointAction.Set */, 30 /* AccessJobCheckpointAction.GetOrSet */)
            BEGIN
                DECLARE @checkpoint_lock NVARCHAR(255) = CONCAT(N'{{schema}}.checkpoint:', @p_job_id, N':', @p_checkpoint_kind_code, N':', @p_checkpoint_name);
                DECLARE @checkpoint_lock_result INT;
                -- Positional: resource, mode, owner, timeout (-1 waits like any lock).
                EXEC @checkpoint_lock_result = sp_getapplock @checkpoint_lock, 'Exclusive', 'Transaction', -1;
                IF @checkpoint_lock_result < 0
                    THROW 51205, 'ACTA:CHECKPOINT_LOCK:The checkpoint lock was not granted (deadlock victim or cancelled).', 1;
            END

        -- A write lands only while this attempt holds the job's row, update-locked to commit after the checkpoint lock
        -- (docs/sql-internals.md, "Execution fence"). Reads take no lock.
        IF @p_action IN (10 /* AccessJobCheckpointAction.Set */, 30 /* AccessJobCheckpointAction.GetOrSet */, 50 /* AccessJobCheckpointAction.Delete */)
            BEGIN
                IF NOT EXISTS (
                    SELECT 1
                    FROM {{schema}}.jobs_state r WITH (UPDLOCK, ROWLOCK)
                    WHERE
                        r.job_id = @p_job_id
                        AND r.job_status_code = 50 /* JobStatusCode.Executing */
                        AND r.execution_number = @p_execution_number
                        AND r.leased_by_worker_id = @p_leased_by_worker_id
                )
                    THROW 50012, 'ACTA:EXECUTION_FENCED:access_job_checkpoint: the job is no longer executing this attempt.', 1;
            END

        DECLARE @now DATETIME2(7) = SYSUTCDATETIME();
        DECLARE @row TABLE (
            found INT NOT NULL,
            value_format_id TINYINT NULL,
            value VARBINARY(MAX) NULL,
            version BIGINT NULL
        );

        IF @p_action = 10 /* AccessJobCheckpointAction.Set */
            BEGIN

                UPDATE jv
                SET
                    value_format_id = @p_value_format_id,
                    value = @p_value,
                    execution_number = @p_execution_number,
                    modified_at_utc = @now,
                    version = version + 1
                FROM {{schema}}.checkpoints AS jv WITH (UPDLOCK)
                WHERE
                    jv.job_id = @p_job_id
                    AND jv.checkpoint_kind_code = @p_checkpoint_kind_code
                    AND jv.checkpoint_name = @p_checkpoint_name;

                IF @@ROWCOUNT = 0
                    BEGIN
                        INSERT INTO {{schema}}.checkpoints (
                            job_id, checkpoint_kind_code, checkpoint_name,
                            value_format_id, value, execution_number,
                            created_at_utc, modified_at_utc, version
                        )
                        VALUES (
                            @p_job_id, @p_checkpoint_kind_code, @p_checkpoint_name,
                            @p_value_format_id, @p_value, @p_execution_number,
                            @now, @now, 0
                        );
                    END

                INSERT INTO @row (found, value_format_id, value, version) VALUES (1, NULL, NULL, NULL);
            END
        ELSE IF @p_action = 20 /* AccessJobCheckpointAction.Get */
            BEGIN
                INSERT INTO @row (found, value_format_id, value, version)
                SELECT
                    1,
                    jv.value_format_id,
                    jv.value,
                    jv.version
                FROM {{schema}}.checkpoints AS jv
                WHERE
                    jv.job_id = @p_job_id
                    AND jv.checkpoint_kind_code = @p_checkpoint_kind_code
                    AND jv.checkpoint_name = @p_checkpoint_name;

                IF @@ROWCOUNT = 0
                    BEGIN
                        INSERT INTO @row (found, value_format_id, value, version) VALUES (0, NULL, NULL, NULL);
                    END
            END
        ELSE IF @p_action = 30 /* AccessJobCheckpointAction.GetOrSet */
            BEGIN

                INSERT INTO @row (found, value_format_id, value, version)
                SELECT
                    1,
                    jv.value_format_id,
                    jv.value,
                    jv.version
                FROM {{schema}}.checkpoints AS jv WITH (UPDLOCK)
                WHERE
                    jv.job_id = @p_job_id
                    AND jv.checkpoint_kind_code = @p_checkpoint_kind_code
                    AND jv.checkpoint_name = @p_checkpoint_name;

                IF @@ROWCOUNT = 0
                    BEGIN
                        INSERT INTO {{schema}}.checkpoints (
                            job_id, checkpoint_kind_code, checkpoint_name,
                            value_format_id, value, execution_number,
                            created_at_utc, modified_at_utc, version
                        )
                        VALUES (
                            @p_job_id, @p_checkpoint_kind_code, @p_checkpoint_name,
                            @p_value_format_id, @p_value, @p_execution_number,
                            @now, @now, 0
                        );

                        INSERT INTO @row (found, value_format_id, value, version)
                        VALUES (1, @p_value_format_id, @p_value, 0);
                    END

            END
        ELSE IF @p_action = 40 /* AccessJobCheckpointAction.Exists */
            BEGIN
                INSERT INTO @row (found, value_format_id, value, version)
                SELECT
                    CASE WHEN EXISTS (
                        SELECT 1
                        FROM {{schema}}.checkpoints AS jv
                        WHERE
                            jv.job_id = @p_job_id
                            AND jv.checkpoint_kind_code = @p_checkpoint_kind_code
                            AND jv.checkpoint_name = @p_checkpoint_name
                    ) THEN 1 ELSE 0 END,
                    NULL,
                    NULL,
                    NULL;
            END
        ELSE IF @p_action = 50 /* AccessJobCheckpointAction.Delete */
            BEGIN
                DELETE FROM {{schema}}.checkpoints
                WHERE
                    job_id = @p_job_id
                    AND checkpoint_kind_code = @p_checkpoint_kind_code
                    AND checkpoint_name = @p_checkpoint_name;

                INSERT INTO @row (found, value_format_id, value, version)
                VALUES (CASE WHEN @@ROWCOUNT > 0 THEN 1 ELSE 0 END, NULL, NULL, NULL);
            END
        ELSE
            BEGIN
                THROW 50002, 'access_job_checkpoint received an unknown action.', 1;
            END

        SELECT
            found,
            value_format_id,
            value,
            version
        FROM @row;

        IF @entry_trancount = 0
            COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF @entry_trancount = 0 AND XACT_STATE() <> 0
            ROLLBACK TRANSACTION;
        THROW;
    END CATCH;
END;
