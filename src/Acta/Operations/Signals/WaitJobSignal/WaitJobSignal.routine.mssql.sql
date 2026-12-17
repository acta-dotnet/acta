/* Arbiter for one durable wait: Set wins even past the due, an overdue Pending flips to Expired, Expired replays
   TimedOut forever. */
/* SQL Server arbitrates holding the checkpoint's own lock, taken first. */
/* Arming is one-directional. A NULL due_at_utc is armed when the caller carries a bound (a length, or an
   instant: a group's stored deadline), so code redeployed with a bound can un-strand a wait suspended without
   one; a stored due is never overwritten, never extended, and never cleared by a subsequent unbounded call. */
/* Two first arrivals of one wait resolve against one row. */
/* SQL Server needs no re-read after a lost insert: the checkpoint's own lock (docs/sql-internals.md, "Step,
   checkpoint and rate locks") makes a concurrent first arrival wait and then read the winner's row, arriving at
   the same resolution instead of racing the insert. */
/* A checkpoint this call arms at or past its due is armed Expired, so a child landing after it cannot revive the
   wait, and the wait times out now. Only an instant can be due already: a length is positive, so a wait armed
   with one suspends once before it can expire. */
/* On SQL Server the arm is the last act of its branch, which is what suspends such a wait once. */
CREATE OR ALTER PROCEDURE {{schema}}.wait_job_signal
    @p_job_id BIGINT,
    @p_execution_number BIGINT,
    @p_leased_by_worker_id INT,
    @p_checkpoint_kind_code TINYINT,
    @p_checkpoint_name VARCHAR(128),
    @p_timeout_seconds INT = NULL,
    @p_due_at_utc DATETIME2(3) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @entry_trancount INT = @@TRANCOUNT;
    BEGIN TRY
        IF @entry_trancount = 0
            BEGIN TRANSACTION;

        DECLARE @now DATETIME2(3) = SYSUTCDATETIME();
        DECLARE @state TINYINT, @fmt TINYINT = 0;
        DECLARE @val VARBINARY(MAX) = NULL;
        DECLARE @due DATETIME2(3) = NULL;
        DECLARE @outcome SMALLINT;
        DECLARE @expired_due DATETIME2(3) = NULL;
        DECLARE @arm_due DATETIME2(3) = COALESCE(@p_due_at_utc, DATEADD(SECOND, @p_timeout_seconds, @now));
        DECLARE @arm_state TINYINT = CASE
            WHEN @arm_due <= @now THEN 150 /* CheckpointStatus.Expired */
            ELSE 10 /* CheckpointStatus.Pending */
        END;

        DECLARE @checkpoint_lock NVARCHAR(255) = CONCAT(N'{{schema}}.checkpoint:', @p_job_id, N':', @p_checkpoint_kind_code, N':', @p_checkpoint_name);
        DECLARE @checkpoint_lock_result INT;
        -- sp_getapplock's arguments are positional: resource, mode, owner, timeout (-1 waits like any lock).
        EXEC @checkpoint_lock_result = sp_getapplock @checkpoint_lock, 'Exclusive', 'Transaction', -1;
        IF @checkpoint_lock_result < 0
            THROW 51205, 'ACTA:CHECKPOINT_LOCK:The checkpoint lock was not granted (deadlock victim or cancelled).', 1;

        /* The wait changes the checkpoint only while this attempt holds the job's row (docs/sql-internals.md, "Execution
           fence"). */
        /* SQL Server update-locks that row to the commit, after the checkpoint lock. */
        IF NOT EXISTS (
            SELECT 1
            FROM {{schema}}.jobs_state r WITH (UPDLOCK, ROWLOCK)
            WHERE
                r.job_id = @p_job_id
                AND r.job_status_code = 50 /* JobStatus.Executing */
                AND r.execution_number = @p_execution_number
                AND r.leased_by_worker_id = @p_leased_by_worker_id
        )
            THROW 50012, 'ACTA:EXECUTION_FENCED:wait_job_signal: the job is no longer executing this attempt.', 1;

        SELECT
            @state = checkpoint_status_code,
            @fmt = value_format_id,
            @val = value,
            @due = due_at_utc
        FROM {{schema}}.checkpoints WITH (UPDLOCK)
        WHERE job_id = @p_job_id AND checkpoint_kind_code = @p_checkpoint_kind_code AND checkpoint_name = @p_checkpoint_name;

        IF @state = 110 /* CheckpointStatus.Set */
            BEGIN
                SET @outcome = 2 /* WaitJobSignalOutcomeCode.ContinueSet */;
            END
        ELSE IF @state = 150 /* CheckpointStatus.Expired */
            BEGIN
                SET @outcome = 3 /* WaitJobSignalOutcomeCode.TimedOut */;
                SET @fmt = 0 /* JobPayloadFormat.None */;
                SET @val = NULL;
            END
        ELSE IF @state = 10 /* CheckpointStatus.Pending */ AND @due IS NOT NULL AND @due <= @now
            BEGIN
                UPDATE {{schema}}.checkpoints
                SET
                    checkpoint_status_code = 150 /* CheckpointStatus.Expired */,
                    execution_number = @p_execution_number,
                    modified_at_utc = @now,
                    version = version + 1
                WHERE job_id = @p_job_id AND checkpoint_kind_code = @p_checkpoint_kind_code AND checkpoint_name = @p_checkpoint_name;

                SET @outcome = 3 /* WaitJobSignalOutcomeCode.TimedOut */;
                SET @expired_due = @due;
                SET @fmt = 0 /* JobPayloadFormat.None */;
                SET @val = NULL;
            END
        ELSE
            BEGIN
                SET @outcome = 1 /* WaitJobSignalOutcomeCode.SuspendPending */;
                IF @state IS NULL
                    BEGIN
                        INSERT INTO {{schema}}.checkpoints (
                            job_id, checkpoint_kind_code, checkpoint_name, checkpoint_status_code, due_at_utc, value_format_id, value,
                            execution_number, created_at_utc, modified_at_utc, version
                        )
                        VALUES (
                            @p_job_id, @p_checkpoint_kind_code, @p_checkpoint_name, @arm_state, @arm_due,
                            0 /* JobPayloadFormat.None */, NULL, @p_execution_number, @now, @now, 0
                        );
                        IF @arm_state = 150 /* CheckpointStatus.Expired */
                            BEGIN
                                SET @outcome = 3 /* WaitJobSignalOutcomeCode.TimedOut */;
                                SET @expired_due = @arm_due;
                            END
                    END
                ELSE IF @state = 10 /* CheckpointStatus.Pending */ AND @due IS NULL AND @arm_due IS NOT NULL
                    BEGIN
                        UPDATE {{schema}}.checkpoints
                        SET
                            checkpoint_status_code = @arm_state,
                            due_at_utc = @arm_due,
                            execution_number = @p_execution_number,
                            modified_at_utc = @now,
                            version = version + 1
                        WHERE
                            job_id = @p_job_id AND checkpoint_kind_code = @p_checkpoint_kind_code AND checkpoint_name = @p_checkpoint_name
                            AND checkpoint_status_code = 10 /* CheckpointStatus.Pending */
                            AND due_at_utc IS NULL;
                        IF @arm_state = 150 /* CheckpointStatus.Expired */
                            BEGIN
                                SET @outcome = 3 /* WaitJobSignalOutcomeCode.TimedOut */;
                                SET @expired_due = @arm_due;
                            END
                    END
                SET @fmt = 0 /* JobPayloadFormat.None */;
                SET @val = NULL;
            END

        -- An expiry this call made reaches the timeline, a child named as its parent named it; a replayed one does not.
        IF @expired_due IS NOT NULL
            INSERT INTO {{schema}}.events (
                event_code, created_at_utc, namespace_id,
                entity_code, entity_id,
                definition_id, tenant_id, lineage_root_job_id,
                worker_id, execution_number,
                event_message, details_format_id, details
            )
            SELECT
                26 /* EventCode.JobWaitExpired */, @now, j.namespace_id,
                4 /* EntityKind.Job */, j.job_id,
                j.definition_id, j.tenant_id, COALESCE(j.lineage_root_job_id, j.job_id),
                @p_leased_by_worker_id, @p_execution_number,
                N'The wait for '
                + CASE
                    WHEN @p_checkpoint_kind_code = 50 /* CheckpointKind.Child */
                        THEN N'child ' + COALESCE(
                            N'''' + ch.idempotency_key COLLATE DATABASE_DEFAULT + N'''',
                            N'job_' + SUBSTRING(@p_checkpoint_name, 11, 32)
                        )
                    ELSE N'signal ''' + @p_checkpoint_name + N''''
                END + N' expired.',
                1 /* JobPayloadFormat.Json */,
                CAST(
                    '{"kind":"'
                    + CASE WHEN @p_checkpoint_kind_code = 50 /* CheckpointKind.Child */ THEN 'child' ELSE 'signal' END
                    + '","name":"'
                    -- STRING_ESCAPE answers NVARCHAR, and the details are UTF-8 bytes: the cast names a UTF-8 collation, or a key
                    -- outside the database's code page is lost. It also writes a slash as \/, which the other providers do not, and
                    -- a map child's name holds one.
                    + CAST(
                        REPLACE(
                            STRING_ESCAPE(COALESCE(ch.idempotency_key COLLATE DATABASE_DEFAULT, @p_checkpoint_name), 'json'),
                            '\/',
                            '/'
                        ) COLLATE Latin1_General_100_BIN2_UTF8 AS VARCHAR(1024)
                    )
                    -- Only a child wait whose child is still stored carries its ref.
                    + COALESCE('","child":"job_' + LOWER(REPLACE(CONVERT(CHAR(36), ch.job_ref), '-', '')), '')
                    + '","dueAtUtc":"' + CONVERT(VARCHAR(23), @expired_due, 126) + 'Z"}'
                    AS VARBINARY(MAX)
                )
            FROM {{schema}}.jobs j
            LEFT JOIN {{schema}}.jobs ch
                ON
                    @p_checkpoint_kind_code = 50 /* CheckpointKind.Child */
                    AND ch.parent_job_id = j.job_id
                    /* A seek on the child's ref, the latch name's tail, so no sibling row is read. */
                    /* On SQL Server no sibling row's lock is waited on either. */
                    AND ch.job_ref = TRY_CAST(
                        SUBSTRING(@p_checkpoint_name, 11, 8) + '-' + SUBSTRING(@p_checkpoint_name, 19, 4) + '-'
                        + SUBSTRING(@p_checkpoint_name, 23, 4) + '-' + SUBSTRING(@p_checkpoint_name, 27, 4) + '-'
                        + SUBSTRING(@p_checkpoint_name, 31, 12) AS UNIQUEIDENTIFIER
                    )
            WHERE j.job_id = @p_job_id AND j.event_recording_code = 20 /* EventRecording.Audit */;

        SELECT
            @outcome AS outcome_code,
            @fmt AS value_format_id,
            @val AS value;

        IF @entry_trancount = 0
            COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF @entry_trancount = 0 AND XACT_STATE() <> 0
            ROLLBACK TRANSACTION;
        THROW;
    END CATCH;
END;
