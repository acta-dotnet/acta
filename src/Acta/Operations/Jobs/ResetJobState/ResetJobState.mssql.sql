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

    /* The scheduler's firing envelope and the reset count are not the handler's state and stay. */
    /* A checkpoint another transaction holds is passed (docs/sql-internals.md, "Step, checkpoint and rate locks"):
       its write lands after the reset. */
    DELETE FROM {{schema}}.checkpoints WITH (UPDLOCK, ROWLOCK, READPAST)
    WHERE
        job_id = @p_job_id
        AND checkpoint_kind_code NOT IN (60 /* CheckpointKind.Firing */, 70 /* CheckpointKind.Reset */);
    DELETE FROM {{schema}}.steps
    WHERE job_id = @p_job_id;

    -- The reset is counted on the job's reset record, whose version is the count a step's idempotency key is made
    -- from.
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
