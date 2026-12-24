SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @entry_trancount INT = @@TRANCOUNT;
BEGIN TRY
    IF @entry_trancount = 0
        BEGIN TRANSACTION;

    DECLARE @now DATETIME2(7) = SYSUTCDATETIME();
    DECLARE
        @status TINYINT, @namespace_id INT,
        @lineage_root_job_id BIGINT, @definition_id INT, @tenant_id INT, @execution_number BIGINT, @event_recording TINYINT,
        @job_ref UNIQUEIDENTIFIER, @reset_count BIGINT;

    /* Each signal and child latch the job holds takes its named lock first, in name order and before the job's row
       (docs/sql-internals.md, "Step, checkpoint and rate locks"). */
    /* SQL Server's completion reads the checkpoint an attempt awaited before it tests that attempt's fence, so one sent
       for an attempt the job has left holds a checkpoint the delete below would pass. */
    DECLARE @checkpoint_locks TABLE (name NVARCHAR(255) COLLATE Latin1_General_100_BIN2_UTF8 NOT NULL PRIMARY KEY);
    INSERT INTO @checkpoint_locks (name)
    SELECT CONCAT(N'{{schema}}.checkpoint:', c.job_id, N':', c.checkpoint_kind_code, N':', c.checkpoint_name)
    FROM {{schema}}.checkpoints c
    WHERE
        c.job_id = @p_job_id
        AND c.checkpoint_kind_code IN (20 /* CheckpointKind.Signal */, 50 /* CheckpointKind.Child */);
    DECLARE @checkpoint_lock NVARCHAR(255) = (SELECT MIN(name) FROM @checkpoint_locks), @checkpoint_lock_result INT;
    WHILE @checkpoint_lock IS NOT NULL
        BEGIN
            -- Positional: resource, mode, owner, timeout (-1 waits like any lock).
            EXEC @checkpoint_lock_result = sp_getapplock @checkpoint_lock, 'Exclusive', 'Transaction', -1;
            IF @checkpoint_lock_result < 0
                THROW 51205, 'ACTA:CHECKPOINT_LOCK:The checkpoint lock was not granted (deadlock victim or cancelled).', 1;
            -- TOP and not MIN: a job holds a latch for each child it waited for, and MIN, under a plan kept from a job
            -- with few names, reads every name still left.
            SET @checkpoint_lock = (SELECT TOP (1) name FROM @checkpoint_locks WHERE name > @checkpoint_lock ORDER BY name);
        END;

    SELECT
        @status = r.job_status_code,
        @namespace_id = j.namespace_id,
        @lineage_root_job_id = COALESCE(j.lineage_root_job_id, j.job_id),
        @definition_id = j.definition_id,
        @tenant_id = j.tenant_id,
        @execution_number = r.execution_number,
        @event_recording = j.event_recording_code,
        @job_ref = j.job_ref
    FROM {{schema}}.jobs_state r WITH (UPDLOCK, ROWLOCK)
    INNER JOIN {{schema}}.jobs j ON j.job_id = r.job_id
    WHERE
        r.job_id = @p_job_id
        AND r.job_status_code = 50 /* JobStatus.Executing */
        AND r.execution_number = @p_execution_number
        AND r.leased_by_worker_id = @p_leased_by_worker_id
    OPTION (FORCE ORDER, LOOP JOIN);

    /* The reset clears nothing unless the attempt still holds the job's row (docs/sql-internals.md, "Execution
       fence"). */
    /* SQL Server update-locks that row to the commit, and answers no row when the attempt lost it. */
    IF @status IS NULL
        BEGIN

            GOTO Finish;
        END;

    /* A signal or latch first stored since those names were read has no lock taken, and such a completion may hold it:
       the reset then raises 51205, and sent again it reads the name and waits for its lock. */
    /* A row this read cannot share is passed, as the delete below passes it, and stays as its writer leaves it: to wait
       for a writer that asks for the job's row next would be a deadlock. A completion only update-locks its row, so
       this read sees it. */
    IF EXISTS (
        SELECT 1
        FROM {{schema}}.checkpoints c WITH (READCOMMITTEDLOCK, READPAST, ROWLOCK)
        CROSS APPLY (
            SELECT CONCAT(N'{{schema}}.checkpoint:', c.job_id, N':', c.checkpoint_kind_code, N':', c.checkpoint_name) AS name
        ) l
        WHERE
            c.job_id = @p_job_id
            AND c.checkpoint_kind_code IN (20 /* CheckpointKind.Signal */, 50 /* CheckpointKind.Child */)
            -- TOP and not a plain match: under a plan kept from a job with few names, a plain match can read every name
            -- for each checkpoint.
            AND NOT EXISTS (
                SELECT 1
                FROM (SELECT TOP (1) t.name FROM @checkpoint_locks t WHERE t.name >= l.name ORDER BY t.name) k
                WHERE k.name = l.name
            )
    )
        THROW 51205, 'ACTA:CHECKPOINT_LOCK:A signal or child latch was stored after the checkpoint names were read.', 1;

    /* The scheduler's firing envelope and the reset count are not the handler's state and stay. */
    /* A checkpoint another transaction holds is passed (docs/sql-internals.md, "Step, checkpoint and rate locks"):
       it stays as that transaction leaves it. */
    DELETE FROM {{schema}}.checkpoints WITH (UPDLOCK, ROWLOCK, READPAST)
    WHERE
        job_id = @p_job_id
        AND checkpoint_kind_code NOT IN (60 /* CheckpointKind.Firing */, 70 /* CheckpointKind.Reset */);
    DELETE FROM {{schema}}.steps
    WHERE job_id = @p_job_id;

    -- The reset is counted on the job's reset record, whose version is the count a step is recorded under.
    UPDATE {{schema}}.checkpoints
    SET
        execution_number = @execution_number,
        modified_at_utc = @now,
        @reset_count = version = version + 1
    WHERE job_id = @p_job_id AND checkpoint_kind_code = 70 /* CheckpointKind.Reset */ AND checkpoint_name = 'sys.reset';

    IF @@ROWCOUNT = 0
        BEGIN
            INSERT INTO {{schema}}.checkpoints (
                job_id, checkpoint_kind_code, checkpoint_name,
                value_format_id, execution_number,
                created_at_utc, modified_at_utc, version
            )
            VALUES (
                @p_job_id, 70 /* CheckpointKind.Reset */, 'sys.reset',
                0 /* JobPayloadFormat.None */, @execution_number,
                @now, @now, 1
            );

            SET @reset_count = 1;
        END

    -- The job's own handler asked for the reset, so the job's ref is the actor.
    IF @event_recording = 20 /* EventRecording.Audit */
        BEGIN
            INSERT INTO {{schema}}.events (
                event_code, created_at_utc, namespace_id,
                entity_code, entity_id,
                definition_id, tenant_id, lineage_root_job_id,
                execution_number,
                actor
            )
            VALUES (
                24 /* EventCode.JobStateReset */, @now, @namespace_id,
                4 /* EntityKind.Job */, @p_job_id,
                @definition_id, @tenant_id, @lineage_root_job_id,
                @execution_number,
                'job_' + LOWER(REPLACE(CONVERT(CHAR(36), @job_ref), '-', ''))
            );
        END

Finish:

    SELECT @reset_count AS reset_count WHERE @status IS NOT NULL;

    IF @entry_trancount = 0
        COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF @entry_trancount = 0 AND XACT_STATE() <> 0
        ROLLBACK TRANSACTION;
    THROW;
END CATCH;
