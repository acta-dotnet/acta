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
    DECLARE @lane_id BIGINT;

    -- Lock order: the lane, then the job's rows (docs/sql-internals.md, "Lane lock order"). lane_id never changes,
    -- so the unlocked read that finds it is safe.
    SELECT @lane_id = r.lane_id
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
                CAST(NULL AS BIGINT) AS version,
                CAST(0 AS TINYINT) AS lane_promoted;
            GOTO Finish;
        END;

    IF @p_expected_version IS NOT NULL AND @version <> @p_expected_version
        BEGIN

            SELECT
                CAST(5 /* ControlAction.VersionConflict */ AS TINYINT) AS action,
                @from_status AS status,
                @version AS version,
                CAST(0 AS TINYINT) AS lane_promoted;
            GOTO Finish;
        END;

    -- A pause of a job already paused writes nothing, as a repeat raise does not.
    IF @from_status = 30 /* JobStatus.Paused */
        BEGIN

            SELECT
                CAST(6 /* ControlAction.AlreadyInState */ AS TINYINT) AS action,
                @from_status AS status,
                @version AS version,
                CAST(0 AS TINYINT) AS lane_promoted;
            GOTO Finish;
        END;

    IF
        @from_status NOT IN (
            40 /* JobStatus.Idle */,
            20 /* JobStatus.Suspended */,
            10 /* JobStatus.Ready */,
            15 /* JobStatus.Blocked */
        )
        BEGIN

            SELECT
                CAST(3 /* ControlAction.Rejected */ AS TINYINT) AS action,
                @from_status AS status,
                @version AS version,
                CAST(0 AS TINYINT) AS lane_promoted;
            GOTO Finish;
        END;

    UPDATE {{schema}}.jobs_state
    SET
        job_status_code = 30 /* JobStatus.Paused */,
        -- Always a next run: a resume re-arms a one-shot at it, and a slot's resume decides Idle or Ready for itself.
        next_run_at_utc = COALESCE(next_run_at_utc, @now),
        modified_at_utc = @now,
        version = version + 1
    WHERE job_id = @p_job_id;
    SET @version = @version + 1;

    /* A paused running member leaves its lane with no runner, so the lane hands on as a settle would: to its first
       unfinished member by position if that member is Blocked and no member runs. Such a member is an older one a
       restart left waiting. */
    /* The order of its locks: docs/sql-internals.md, "Lane lock order". */
    DECLARE @head_id BIGINT, @head_status TINYINT, @promoted INT = 0;
    IF @lane_id IS NOT NULL AND @from_status IN (10 /* JobStatus.Ready */, 20 /* JobStatus.Suspended */)
        BEGIN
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

            IF @head_status = 15 /* JobStatus.Blocked */
                AND NOT EXISTS (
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
                BEGIN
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
        END;

    INSERT INTO {{schema}}.events (
        event_code, created_at_utc, namespace_id,
        entity_code, entity_id,
        definition_id, tenant_id, lineage_root_job_id,
        execution_number,
        event_message, actor, details_format_id, details
    )
    VALUES (
        16 /* EventCode.JobPaused */, @now, @namespace_id,
        4 /* EntityKind.Job */, @p_job_id,
        @definition_id, @tenant_id, @lineage_root_job_id,
        @execution_number,
        @p_event_message, @p_actor, @p_details_format_id, @p_details
    );

    SELECT
        CAST(1 /* ControlAction.Applied */ AS TINYINT) AS action,
        CAST(30 /* JobStatus.Paused */ AS TINYINT) AS status,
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
