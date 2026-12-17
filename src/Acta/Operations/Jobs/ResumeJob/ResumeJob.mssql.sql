SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @entry_trancount INT = @@TRANCOUNT;
BEGIN TRY
    IF @entry_trancount = 0
        BEGIN TRANSACTION;

    DECLARE @now DATETIME2(7) = SYSUTCDATETIME();
    DECLARE
        @from_status TINYINT, @namespace_id INT,
        @lineage_root_job_id BIGINT, @definition_id INT, @tenant_id INT, @execution_number BIGINT,
        @version BIGINT;
    DECLARE @lane_id BIGINT, @lane_position BIGINT, @to_status TINYINT = 10 /* JobStatus.Ready */;

    /* Lock order: the lane, then the job's rows (docs/sql-internals.md, "Lane lock order"). lane_id never changes,
       so the unlocked read that finds it is safe. */
    /* Nor does lane_position, read with it. */
    SELECT @lane_id = r.lane_id, @lane_position = r.lane_position
    FROM {{schema}}.jobs_state r
    WHERE r.job_id = @p_job_id;

    IF @lane_id IS NOT NULL
        SELECT @lane_id = l.lane_id
        FROM {{schema}}.lanes l WITH (UPDLOCK, ROWLOCK)
        WHERE l.lane_id = @lane_id;

    SELECT
        @from_status = r.job_status_code,
        @namespace_id = j.namespace_id,
        @lineage_root_job_id = COALESCE(j.lineage_root_job_id, j.job_id),
        @definition_id = j.definition_id,
        @tenant_id = j.tenant_id,
        @execution_number = r.execution_number,
        @version = r.version
    FROM {{schema}}.jobs_state r WITH (UPDLOCK, ROWLOCK)
    INNER JOIN {{schema}}.jobs j ON j.job_id = r.job_id
    WHERE r.job_id = @p_job_id
    OPTION (FORCE ORDER, LOOP JOIN);

    IF @from_status IS NULL
        BEGIN

            SELECT
                CAST(2 /* ControlAction.NotFound */ AS TINYINT) AS action,
                CAST(NULL AS TINYINT) AS status,
                CAST(NULL AS BIGINT) AS version;
            GOTO Finish;
        END;

    IF @p_expected_version IS NOT NULL AND @version <> @p_expected_version
        BEGIN

            SELECT
                CAST(5 /* ControlAction.VersionConflict */ AS TINYINT) AS action,
                @from_status AS status,
                @version AS version;
            GOTO Finish;
        END;

    IF @from_status <> 30 /* JobStatus.Paused */
        BEGIN

            SELECT
                CAST(3 /* ControlAction.Rejected */ AS TINYINT) AS action,
                @from_status AS status,
                @version AS version;
            GOTO Finish;
        END;

    -- A slot with no firing outstanding resumes Idle, for admission to find; one paused mid-firing resumes Ready to
    -- run it.
    IF EXISTS (SELECT 1 FROM {{schema}}.jobs j WHERE j.job_id = @p_job_id AND j.job_kind_code = 20 /* JobKind.Permanent */)
        AND NOT EXISTS (
            SELECT 1
            FROM {{schema}}.checkpoints cp
            WHERE cp.job_id = @p_job_id AND cp.checkpoint_kind_code = 60 /* CheckpointKind.Firing */
                AND cp.checkpoint_name = 'sys.firing' AND cp.checkpoint_status_code = 10 /* CheckpointStatus.Pending */
        )
        SET @to_status = 40 /* JobStatus.Idle */;

    -- A laned job resumes Blocked while another member runs or an older member is unfinished (docs/sql-internals.md,
    -- "Lane lock order").
    IF
        @lane_id IS NOT NULL
        AND EXISTS (
            SELECT 1
            FROM {{schema}}.jobs_state o WITH (INDEX (ix_jobs_state_lane), FORCESEEK)
            WHERE
                o.lane_id = @lane_id
                AND o.lane_id IS NOT NULL
                AND o.job_status_code IN (
                    10 /* JobStatus.Ready */, 15 /* JobStatus.Blocked */, 20 /* JobStatus.Suspended */,
                    30 /* JobStatus.Paused */, 50 /* JobStatus.Executing */
                )
                AND o.job_id <> @p_job_id
                AND (
                    o.job_status_code IN (
                        10 /* JobStatus.Ready */, 20 /* JobStatus.Suspended */,
                        50 /* JobStatus.Executing */
                    )
                    OR o.lane_position < @lane_position
                )
        )
        SET @to_status = 15 /* JobStatus.Blocked */;

    UPDATE {{schema}}.jobs_state
    SET
        job_status_code = @to_status,
        -- A resumed job keeps the time it was due at; one already past, or none, runs now. So does a next run that is a
        -- signal or child wait's timeout, which the suspend copied there: the handler sees a raise or a child's landing
        -- that came while the job was paused, or suspends again until that timeout.
        next_run_at_utc = CASE
            WHEN @to_status = 40 /* JobStatus.Idle */ THEN NULL
            WHEN EXISTS (
                SELECT 1
                FROM {{schema}}.checkpoints cp WITH (FORCESEEK)
                WHERE
                    cp.job_id = @p_job_id
                    AND cp.checkpoint_kind_code IN (20 /* CheckpointKind.Signal */, 50 /* CheckpointKind.Child */)
                    AND cp.due_at_utc = jobs_state.next_run_at_utc
            ) THEN @now
            WHEN next_run_at_utc > @now THEN next_run_at_utc
            ELSE @now
        END,
        modified_at_utc = @now,
        version = version + 1
    WHERE job_id = @p_job_id;
    SET @version = @version + 1;

    -- The members parked on the slot evaluate again now that it is Idle.
    IF @to_status = 40 /* JobStatus.Idle */
        UPDATE st
        SET
            next_evaluation_at_utc = @now,
            evaluation_status_code = 10 /* ScheduleEvaluationStatus.Scheduled */,
            modified_at_utc = @now,
            version = st.version + 1
        FROM {{schema}}.schedules_state st WITH (FORCESEEK)
        INNER JOIN {{schema}}.schedules js ON js.schedule_id = st.schedule_id
        WHERE
            js.job_id = @p_job_id
            AND st.evaluation_status_code IN (20 /* ScheduleEvaluationStatus.WaitingForCapacity */, 50 /* ScheduleEvaluationStatus.JobUnavailable */);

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
        @p_event_message, @p_actor, @p_details_format_id, @p_details
    );

    SELECT
        CAST(1 /* ControlAction.Applied */ AS TINYINT) AS action,
        @to_status AS status,
        @version AS version;

Finish:

    IF @entry_trancount = 0
        COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF @entry_trancount = 0 AND XACT_STATE() <> 0
        ROLLBACK TRANSACTION;
    THROW;
END CATCH;
