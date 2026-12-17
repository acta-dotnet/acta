SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @entry_trancount INT = @@TRANCOUNT;
BEGIN TRY
    IF @entry_trancount = 0
        BEGIN TRANSACTION;

    DECLARE @now DATETIME2(7) = SYSUTCDATETIME();
    DECLARE
        @from_status TINYINT, @namespace_id INT,
        @lineage_root_job_id BIGINT, @definition_id INT, @tenant_id INT, @execution_number BIGINT, @worker_id INT, @event_recording TINYINT,
        @parent_job_id BIGINT, @job_ref UNIQUEIDENTIFIER, @retention_seconds INT, @version BIGINT, @lane_id BIGINT, @settled INT;

    -- Lock order: the lane, then the job's rows (docs/sql-internals.md, "Lane lock order"). lane_id never changes,
    -- so the unlocked read that finds it is safe.
    SELECT @lane_id = r.lane_id
    FROM {{schema}}.jobs_state r
    WHERE r.job_id = @p_job_id;

    IF @lane_id IS NOT NULL
        SELECT @lane_id = l.lane_id
        FROM {{schema}}.lanes l WITH (UPDLOCK, ROWLOCK)
        WHERE l.lane_id = @lane_id;

    -- Both of the job's rows: an enqueue of a child from outside a handler holds the jobs row, so the cancel waits
    -- for that transaction and its walk finds the child (docs/sql-internals.md, "A read after a lock").
    SELECT
        @from_status = r.job_status_code,
        @namespace_id = j.namespace_id,
        @lineage_root_job_id = COALESCE(j.lineage_root_job_id, j.job_id),
        @definition_id = j.definition_id,
        @tenant_id = j.tenant_id,
        @execution_number = r.execution_number,
        @event_recording = j.event_recording_code,
        @parent_job_id = j.parent_job_id,
        @job_ref = j.job_ref,
        @worker_id = r.leased_by_worker_id,
        @version = r.version
    FROM {{schema}}.jobs_state r WITH (UPDLOCK, ROWLOCK)
    INNER JOIN {{schema}}.jobs j WITH (UPDLOCK, ROWLOCK) ON j.job_id = r.job_id
    WHERE r.job_id = @p_job_id
    OPTION (FORCE ORDER, LOOP JOIN);

    /* A cancel an ancestor's expired child wait makes lands only while that attempt holds the ancestor's row
       (docs/sql-internals.md, "Execution fence"). An operator's or the engine's cancel carries no fence. */
    /* The ancestor's row and the root's are read unlocked, once this job's rows are locked. */
    IF
        @p_fence_job_id IS NOT NULL
        AND NOT EXISTS (
            SELECT 1
            FROM {{schema}}.jobs_state fr
            WHERE
                fr.job_id = @p_fence_job_id
                AND fr.job_status_code = 50 /* JobStatus.Executing */
                AND fr.execution_number = @p_fence_execution_number
                AND fr.leased_by_worker_id = @p_fence_worker_id
        )
        THROW 50012, 'ACTA:EXECUTION_FENCED:cancel_job: the awaiting job is no longer executing this attempt.', 1;

    -- A descendant walk cancels only while its root is still Cancelled: a child the root enqueued after a restart
    -- commits after that restart, so a walk that finds the child finds the root moved too.
    IF
        @p_walk_root_job_id IS NOT NULL
        AND NOT EXISTS (
            SELECT 1
            FROM {{schema}}.jobs_state wr
            WHERE wr.job_id = @p_walk_root_job_id AND wr.job_status_code = 220 /* JobStatus.Cancelled */
        )
        THROW 50013, 'ACTA:CANCEL_WALK_ENDED:cancel_job: the walk''s root is no longer cancelled.', 1;

    IF @from_status IS NULL
        BEGIN

            SELECT
                CAST(2 /* ControlAction.NotFound */ AS TINYINT) AS action,
                CAST(NULL AS TINYINT) AS status,
                CAST(NULL AS BIGINT) AS parent_job_id,
                CAST(NULL AS UNIQUEIDENTIFIER) AS job_ref,
                CAST(NULL AS BIGINT) AS version,
                CAST(0 AS TINYINT) AS lane_promoted;
            GOTO Finish;
        END;

    IF @p_expected_version IS NOT NULL AND @version <> @p_expected_version
        BEGIN

            SELECT
                CAST(5 /* ControlAction.VersionConflict */ AS TINYINT) AS action,
                @from_status AS status,
                @parent_job_id AS parent_job_id,
                @job_ref AS job_ref,
                @version AS version,
                CAST(0 AS TINYINT) AS lane_promoted;
            GOTO Finish;
        END;

    -- A cancel of a job already cancelled writes nothing, as a repeat raise does not.
    IF @from_status = 220 /* JobStatus.Cancelled */
        BEGIN

            SELECT
                CAST(6 /* ControlAction.AlreadyInState */ AS TINYINT) AS action,
                @from_status AS status,
                @parent_job_id AS parent_job_id,
                @job_ref AS job_ref,
                @version AS version,
                CAST(0 AS TINYINT) AS lane_promoted;
            GOTO Finish;
        END;

    IF
        @from_status NOT IN (
            40 /* JobStatus.Idle */,
            30 /* JobStatus.Paused */,
            20 /* JobStatus.Suspended */,
            10 /* JobStatus.Ready */,
            15 /* JobStatus.Blocked */,
            50 /* JobStatus.Executing */
        )
        BEGIN

            SELECT
                CAST(3 /* ControlAction.Rejected */ AS TINYINT) AS action,
                @from_status AS status,
                @parent_job_id AS parent_job_id,
                @job_ref AS job_ref,
                @version AS version,
                CAST(0 AS TINYINT) AS lane_promoted;
            GOTO Finish;
        END;

    SELECT @retention_seconds = jd.retention_seconds_effective
    FROM {{schema}}.definitions jd
    WHERE jd.definition_id = @definition_id;

    UPDATE {{schema}}.jobs_state
    SET
        job_status_code = 220 /* JobStatus.Cancelled */,
        next_run_at_utc = NULL,
        leased_by_worker_id = NULL,
        lease_expires_at_utc = NULL,
        retention_until_utc = DATEADD(SECOND, @retention_seconds, @now),
        modified_at_utc = @now,
        version = version + 1
    WHERE job_id = @p_job_id;
    SET @version = @version + 1;

    -- A cancelled job's outstanding firing settles with it; a running attempt's completion then finds the row moved
    -- and settles nothing twice.
    UPDATE cp
    SET
        checkpoint_status_code = 220 /* CheckpointStatus.Cancelled */,
        execution_number = NULL,
        modified_at_utc = @now,
        version = cp.version + 1
    FROM {{schema}}.checkpoints cp WITH (FORCESEEK)
    WHERE
        cp.job_id = @p_job_id
        AND cp.checkpoint_kind_code = 60 /* CheckpointKind.Firing */
        AND cp.checkpoint_name = 'sys.firing'
        AND cp.checkpoint_status_code = 10 /* CheckpointStatus.Pending */;
    SET @settled = @@ROWCOUNT;

    -- A charged root releases its schedule's capacity for the envelope settled above, and wakes the schedule when it
    -- waited for it.
    UPDATE st
    SET
        outstanding_count = st.outstanding_count - @settled,
        next_evaluation_at_utc = CASE
            WHEN st.evaluation_status_code = 20 /* ScheduleEvaluationStatus.WaitingForCapacity */ THEN @now
            ELSE st.next_evaluation_at_utc
        END,
        evaluation_status_code = CASE
            WHEN st.evaluation_status_code = 20 /* ScheduleEvaluationStatus.WaitingForCapacity */ THEN 10 /* ScheduleEvaluationStatus.Scheduled */
            ELSE st.evaluation_status_code
        END,
        modified_at_utc = @now,
        version = st.version + 1
    FROM {{schema}}.schedules_state st WITH (FORCESEEK)
    INNER JOIN {{schema}}.jobs j WITH (FORCESEEK) ON j.schedule_id = st.schedule_id
    WHERE
        j.job_id = @p_job_id
        AND @settled > 0;

    /* A cancelled head hands its lane to the next member; a cancelled Blocked follower leaves the head where it is,
       which the promotion reads for itself. */
    /* Promotion runs under the lane lock and re-reads rather than trusting an update that matched nothing. */
    DECLARE @head_id BIGINT, @head_status TINYINT, @promoted INT = 0;
    WHILE @lane_id IS NOT NULL AND @promoted = 0
        BEGIN
            SET @head_id = NULL;
            SET @head_status = NULL;

            SELECT TOP (1)
                @head_id = m.job_id,
                @head_status = m.job_status_code
            FROM {{schema}}.jobs_state m WITH (INDEX (ix_jobs_state_lane), FORCESEEK)
            WHERE
                m.lane_id = @lane_id
                AND m.lane_id IS NOT NULL
                AND m.job_status_code IN (
                    10 /* JobStatus.Ready */, 15 /* JobStatus.Blocked */, 20 /* JobStatus.Suspended */,
                    30 /* JobStatus.Paused */, 50 /* JobStatus.Executing */
                )
            ORDER BY m.lane_position;

            IF @head_status IS NULL OR @head_status <> 15 /* JobStatus.Blocked */
                BREAK;

            -- A restarted member can wait Blocked below a running one, so the first unfinished member is promoted only while
            -- no member runs (docs/sql-internals.md, "Lane lock order").
            IF EXISTS (
                SELECT 1
                FROM {{schema}}.jobs_state o WITH (INDEX (ix_jobs_state_lane), FORCESEEK)
                WHERE
                    o.lane_id = @lane_id
                    AND o.lane_id IS NOT NULL
                    AND o.job_status_code IN (
                        10 /* JobStatus.Ready */, 20 /* JobStatus.Suspended */,
                        50 /* JobStatus.Executing */
                    )
            )
                BREAK;

            UPDATE {{schema}}.jobs_state
            SET
                job_status_code = 10 /* JobStatus.Ready */,
                next_run_at_utc = CASE WHEN next_run_at_utc > @now THEN next_run_at_utc ELSE @now END,
                modified_at_utc = @now,
                version = version + 1
            WHERE
                job_id = @head_id
                AND job_status_code = 15 /* JobStatus.Blocked */;

            SET @promoted = @@ROWCOUNT;
        END;

    /* An executing job's attempt yields first, then the job is cancelled; the cancel's sentence is on the job's
       event alone. The attempt's details lead with its outcome, then the cancel's own: the writer's payload is a
       compact JSON object, so its members follow the outcome once its opening brace is dropped. */
    /* Pure ASCII, so VARCHAR -> VARBINARY is UTF-8. */
    IF @event_recording = 20 /* EventRecording.Audit */ AND @from_status = 50 /* JobStatus.Executing */
        BEGIN
            INSERT INTO {{schema}}.events (
                event_code, created_at_utc, namespace_id,
                worker_id,
                entity_code, entity_id,
                definition_id, tenant_id, lineage_root_job_id,
                execution_number,
                actor, details_format_id, details
            )
            VALUES (
                12 /* EventCode.JobExecutionYielded */, @now, @namespace_id,
                @worker_id,
                4 /* EntityKind.Job */, @p_job_id,
                @definition_id, @tenant_id, @lineage_root_job_id,
                @execution_number,
                @p_actor, 1 /* JobPayloadFormat.Json */,
                CASE
                    WHEN @p_details IS NULL THEN CONVERT(VARBINARY(MAX), '{"outcome":"cancelled"}')
                    ELSE
                        CONVERT(VARBINARY(MAX), '{"outcome":"cancelled",')
                        + SUBSTRING(@p_details, 2, DATALENGTH(@p_details) - 1)
                END
            );
        END;

    -- A caller's own cancel is recorded at every level; one an ancestor's cancel or attempt cascades, only at Audit.
    IF @event_recording = 20 /* EventRecording.Audit */ OR (@p_fence_job_id IS NULL AND @p_walk_root_job_id IS NULL)
        BEGIN
            INSERT INTO {{schema}}.events (
                event_code, created_at_utc, namespace_id,
                entity_code, entity_id,
                definition_id, tenant_id, lineage_root_job_id,
                execution_number,
                event_message, actor, details_format_id, details
            )
            VALUES (
                8 /* EventCode.JobCancelled */, @now, @namespace_id,
                4 /* EntityKind.Job */, @p_job_id,
                @definition_id, @tenant_id, @lineage_root_job_id,
                @execution_number,
                @p_event_message, @p_actor, @p_details_format_id, @p_details
            );
        END

    SELECT
        CAST(1 /* ControlAction.Applied */ AS TINYINT) AS action,
        CAST(220 /* JobStatus.Cancelled */ AS TINYINT) AS status,
        @parent_job_id AS parent_job_id,
        @job_ref AS job_ref,
        @version AS version,
        CAST(CASE WHEN @promoted > 0 THEN 1 ELSE 0 END AS TINYINT) AS lane_promoted;

Finish:

    IF @entry_trancount = 0
        COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF @entry_trancount = 0 AND XACT_STATE() <> 0
        ROLLBACK TRANSACTION;
    THROW;
END CATCH;
