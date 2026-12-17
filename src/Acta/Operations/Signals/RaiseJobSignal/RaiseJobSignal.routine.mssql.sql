CREATE OR ALTER PROCEDURE {{schema}}.raise_job_signal
    @p_job_id BIGINT,
    @p_checkpoint_kind_code TINYINT,
    @p_checkpoint_name VARCHAR(128),
    @p_value_format_id TINYINT,
    @p_value VARBINARY(MAX),
    @p_event_message NVARCHAR(512),
    @p_actor NVARCHAR(128),
    @p_details_format_id TINYINT,
    @p_details VARBINARY(MAX),
    @p_child_job_ref UNIQUEIDENTIFIER,
    @p_child_status TINYINT
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @entry_trancount INT = @@TRANCOUNT;
    BEGIN TRY
        IF @entry_trancount = 0
            BEGIN TRANSACTION;

        DECLARE @now DATETIME2(7) = SYSUTCDATETIME();
        DECLARE @existing TINYINT;
        DECLARE @fmt TINYINT;
        DECLARE @val VARBINARY(MAX);
        DECLARE @due DATETIME2(3);
        DECLARE @expired BIT = 0;
        DECLARE @message NVARCHAR(512);
        DECLARE @landing NVARCHAR(512);
        DECLARE
            @from_status TINYINT, @namespace_id INT, @lineage_root_job_id BIGINT,
            @definition_id INT, @tenant_id INT, @execution_number BIGINT, @event_recording TINYINT;

        -- SQL Server takes the checkpoint's own lock first, as wait_job_signal names it (docs/sql-internals.md, "Step,
        -- checkpoint and rate locks").
        DECLARE @checkpoint_lock NVARCHAR(255) = CONCAT(N'{{schema}}.checkpoint:', @p_job_id, N':', @p_checkpoint_kind_code, N':', @p_checkpoint_name);
        DECLARE @checkpoint_lock_result INT;
        -- sp_getapplock's arguments are positional: resource, mode, owner, timeout (-1 waits like any lock).
        EXEC @checkpoint_lock_result = sp_getapplock @checkpoint_lock, 'Exclusive', 'Transaction', -1;
        IF @checkpoint_lock_result < 0
            THROW 51205, 'ACTA:CHECKPOINT_LOCK:The checkpoint lock was not granted (deadlock victim or cancelled).', 1;

        -- The job's row comes before its checkpoint's in every path, a restart and the retention purge included
        -- (docs/sql-internals.md, "Step, checkpoint and rate locks").
        SELECT
            @from_status = r.job_status_code,
            @namespace_id = j.namespace_id,
            @lineage_root_job_id = COALESCE(j.lineage_root_job_id, j.job_id),
            @definition_id = j.definition_id,
            @tenant_id = j.tenant_id,
            @execution_number = r.execution_number,
            @event_recording = j.event_recording_code
        FROM {{schema}}.jobs_state r WITH (UPDLOCK, ROWLOCK)
        INNER JOIN {{schema}}.jobs j ON j.job_id = r.job_id
        WHERE r.job_id = @p_job_id
        OPTION (FORCE ORDER, LOOP JOIN);

        SELECT @existing = checkpoint_status_code, @fmt = value_format_id, @val = value, @due = due_at_utc
        FROM {{schema}}.checkpoints WITH (UPDLOCK)
        WHERE job_id = @p_job_id AND checkpoint_kind_code = @p_checkpoint_kind_code AND checkpoint_name = @p_checkpoint_name;

        IF @from_status IS NULL
            BEGIN

                SELECT
                    CAST(2 /* ControlAction.NotFound */ AS TINYINT) AS action,
                    CAST(NULL AS TINYINT) AS status;
                GOTO Finish;
            END;

        -- A finished job takes no signal, but a raise repeating the value it holds is already in state, whenever it
        -- comes. It still takes a child's latch, which a restart of it reads, and is not woken.
        IF
            @from_status IN (100 /* JobStatus.Succeeded */, 200 /* JobStatus.Failed */, 220 /* JobStatus.Cancelled */)
            AND @p_checkpoint_kind_code <> 50 /* CheckpointKind.Child */
            BEGIN

                SELECT
                    CAST(
                        CASE
                            WHEN
                                @existing = 110 /* CheckpointStatus.Set */
                                AND @fmt = @p_value_format_id
                                AND (
                                    (@val IS NULL AND @p_value IS NULL)
                                    OR (DATALENGTH(@val) = DATALENGTH(@p_value) AND @val = @p_value)
                                )
                                THEN 6 /* ControlAction.AlreadyInState */
                            ELSE 3 /* ControlAction.Rejected */
                        END AS TINYINT
                    ) AS action,
                    @from_status AS status;
                GOTO Finish;
            END;

        -- A child latch for an outcome the child no longer holds writes nothing: the child was restarted since, and its
        -- next landing raises the latch itself. A purged child has no row, and its latch is raised.
        IF @p_child_job_ref IS NOT NULL AND EXISTS (
            SELECT 1
            FROM {{schema}}.jobs cj
            INNER JOIN {{schema}}.jobs_state c ON c.job_id = cj.job_id
            WHERE cj.job_ref = @p_child_job_ref AND c.job_status_code <> @p_child_status)
            BEGIN
                SELECT
                    CAST(3 /* ControlAction.Rejected */ AS TINYINT) AS action,
                    @from_status AS status;
                GOTO Finish;
            END;

        /* First raise wins: a signal never changes once raised, so a repeat writes nothing. The same value again is
           already in state; another value, or a raise past the wait's deadline, settled Expired or still Pending, is
           rejected: the deadline is the cutoff, not the job's next entry. */
        /* A child's latch is exempt, since a restarted child lands again. */
        /* SQL Server compares the lengths too, so trailing zero bytes never match. */
        IF
            @p_checkpoint_kind_code <> 50 /* CheckpointKind.Child */
            AND (
                @existing IN (110 /* CheckpointStatus.Set */, 150 /* CheckpointStatus.Expired */)
                OR (@existing = 10 /* CheckpointStatus.Pending */ AND @due <= @now)
            )
            BEGIN
                SELECT
                    CAST(
                        CASE
                            WHEN
                                @existing = 110 /* CheckpointStatus.Set */
                                AND @fmt = @p_value_format_id
                                AND (
                                    (@val IS NULL AND @p_value IS NULL)
                                    OR (DATALENGTH(@val) = DATALENGTH(@p_value) AND @val = @p_value)
                                )
                                THEN 6 /* ControlAction.AlreadyInState */
                            ELSE 3 /* ControlAction.Rejected */
                        END AS TINYINT
                    ) AS action,
                    @from_status AS status;
                GOTO Finish;
            END;

        -- No revival: an Expired latch already resolved the wait TimedOut, so a late child latch writes no value and
        -- releases no job. The landing still happened, so it is still recorded: the event below carries a message saying
        -- why it changed nothing, and the verb reports the job's unchanged status.
        SET @expired = CASE WHEN @existing = 150 /* CheckpointStatus.Expired */ THEN 1 ELSE 0 END;
        -- A child's landing names the child as its parent named it, and how it ended; one with no name, or purged, by
        -- its ref.
        DECLARE @child_ref VARCHAR(36) = 'job_' + LOWER(REPLACE(CONVERT(CHAR(36), @p_child_job_ref), '-', ''));
        SET @landing = COALESCE(
            @p_event_message,
            N'Child '
            + COALESCE(
                (SELECT N'''' + c.idempotency_key COLLATE DATABASE_DEFAULT + N'''' FROM {{schema}}.jobs c WHERE c.job_ref = @p_child_job_ref),
                @child_ref
            )
            + N' '
            + CASE @p_child_status
                WHEN 100 /* JobStatus.Succeeded */ THEN N'succeeded'
                WHEN 200 /* JobStatus.Failed */ THEN N'failed'
                ELSE N'cancelled'
            END + N'.'
        );
        SET @message = CASE
            WHEN @expired = 1
                THEN LEFT(COALESCE(@landing + N' ', N'') + N'Signal not applied: the wait had already expired.', 512)
            ELSE @landing
        END;

        IF @expired = 0
            BEGIN
                IF @existing IS NULL
                    INSERT INTO {{schema}}.checkpoints (
                        job_id, checkpoint_kind_code, checkpoint_name, checkpoint_status_code, value_format_id, value,
                        execution_number, created_at_utc, modified_at_utc, version
                    )
                    VALUES (
                        @p_job_id, @p_checkpoint_kind_code, @p_checkpoint_name, 110 /* CheckpointStatus.Set */,
                        @p_value_format_id, @p_value, NULL, @now, @now, 0
                    );
                ELSE
                    UPDATE {{schema}}.checkpoints
                    SET
                        checkpoint_status_code = 110 /* CheckpointStatus.Set */,
                        value_format_id = @p_value_format_id,
                        value = @p_value,
                        execution_number = NULL,
                        modified_at_utc = @now,
                        version = version + 1
                    WHERE
                        job_id = @p_job_id AND checkpoint_kind_code = @p_checkpoint_kind_code AND checkpoint_name = @p_checkpoint_name;
            END

        -- The raise names what was raised: a signal by its name, a child's latch by the child's ref and how it ended.
        -- That it released the job is the reason of the job.resumed beside it. A signal's name is dotted kebab ASCII.
        DECLARE @details VARBINARY(MAX) = CAST('{"signal":"' + @p_checkpoint_name + '"}' AS VARBINARY(MAX));
        IF @p_child_job_ref IS NOT NULL
            SET @details = CAST(
                '{"child":"' + @child_ref + '","status":"'
                + CASE @p_child_status
                    WHEN 100 /* JobStatus.Succeeded */ THEN 'succeeded'
                    WHEN 200 /* JobStatus.Failed */ THEN 'failed'
                    ELSE 'cancelled'
                END
                + '"}'
                AS VARBINARY(MAX)
            );

        IF @event_recording = 20 /* EventRecording.Audit */
            INSERT INTO {{schema}}.events (
                event_code, created_at_utc, namespace_id,
                entity_code, entity_id,
                definition_id, tenant_id, lineage_root_job_id,
                execution_number,
                event_message, actor, details_format_id, details
            )
            VALUES (
                22 /* EventCode.JobSignalRaised */, @now, @namespace_id,
                4 /* EntityKind.Job */, @p_job_id,
                @definition_id, @tenant_id, @lineage_root_job_id,
                @execution_number,
                @message, @p_actor,
                CASE WHEN @details IS NULL THEN 0 /* JobPayloadFormat.None */ ELSE 1 /* JobPayloadFormat.Json */ END,
                @details
            );

        -- Only the checkpoint the job waits on releases it; any other raise is stored for the wait that will read it.
        IF @from_status = 20 /* JobStatus.Suspended */ AND @existing = 10 /* CheckpointStatus.Pending */
            BEGIN
                UPDATE {{schema}}.jobs_state
                SET
                    job_status_code = 10 /* JobStatus.Ready */,
                    next_run_at_utc = @now,
                    modified_at_utc = @now,
                    version = version + 1
                WHERE job_id = @p_job_id;

                IF @event_recording = 20 /* EventRecording.Audit */
                    INSERT INTO {{schema}}.events (
                        event_code, created_at_utc, namespace_id,
                        entity_code, entity_id,
                        definition_id, tenant_id, lineage_root_job_id,
                        execution_number,
                        event_message, actor, details_format_id, details
                    )
                    VALUES (
                        20 /* EventCode.JobResumed */, @now, @namespace_id,
                        4 /* EntityKind.Job */, @p_job_id,
                        @definition_id, @tenant_id, @lineage_root_job_id,
                        @execution_number,
                        @landing, @p_actor, @p_details_format_id, @p_details
                    );

                SELECT
                    CAST(1 /* ControlAction.Applied */ AS TINYINT) AS action,
                    CAST(10 /* JobStatus.Ready */ AS TINYINT) AS status;
                GOTO Finish;
            END

        SELECT
            CAST(1 /* ControlAction.Applied */ AS TINYINT) AS action,
            @from_status AS status;

    Finish:

        IF @entry_trancount = 0
            COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF @entry_trancount = 0 AND XACT_STATE() <> 0
            ROLLBACK TRANSACTION;
        THROW;
    END CATCH;
END;
