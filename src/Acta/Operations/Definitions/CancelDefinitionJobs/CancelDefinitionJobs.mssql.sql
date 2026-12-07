SET NOCOUNT ON;
SET XACT_ABORT ON;

-- One pass of a retire: the retired definition's parked jobs with the lowest ids after @p_after_job_id, at most
-- @p_pass_size of them, which every table below is bounded by.
DECLARE @entry_trancount INT = @@TRANCOUNT;
DECLARE @now DATETIME2(7) = SYSUTCDATETIME();
DECLARE @retention_seconds INT;
DECLARE @slice TABLE (
    job_id BIGINT NOT NULL PRIMARY KEY,
    parent_job_id BIGINT NULL,
    job_ref UNIQUEIDENTIFIER NOT NULL,
    namespace_id INT NOT NULL,
    tenant_id INT NULL,
    definition_id INT NOT NULL,
    lineage_root_job_id BIGINT NOT NULL,
    event_recording_code TINYINT NOT NULL,
    lane_id BIGINT NULL);
DECLARE @cancelled TABLE (
    job_id BIGINT NOT NULL PRIMARY KEY,
    execution_number BIGINT NOT NULL);
DECLARE @settled TABLE (job_id BIGINT NOT NULL PRIMARY KEY);
DECLARE @lanes TABLE (lane_id BIGINT NOT NULL PRIMARY KEY);
DECLARE @heads TABLE (job_id BIGINT NOT NULL PRIMARY KEY);
DECLARE @lane_cursor BIGINT = 0, @lane_next BIGINT, @lane_locked BIGINT, @promoted INT = 0;
DECLARE @lock_result INT, @lock_resource NVARCHAR(255);

BEGIN TRY
    IF @entry_trancount = 0
        BEGIN TRANSACTION;

    -- The namespace's schedule lock, exclusive, as the retire takes it, before any row lock (docs/sql-internals.md,
    -- "Schedule lock"): a pass releases schedule capacity, which a completion releases under the lock held shared.
    SELECT @lock_resource = N'{{schema}}.schedules.' + CAST(jd.namespace_id AS NVARCHAR(12))
    FROM {{schema}}.definitions jd
    WHERE
        jd.definition_id = @p_definition_id
        AND jd.namespace_id = @p_namespace_id;

    IF @lock_resource IS NOT NULL
        BEGIN
            EXEC @lock_result = sys.sp_getapplock @lock_resource, 'Exclusive', 'Transaction', -1;
            IF @lock_result < 0
                THROW 51205, 'ACTA:SCHEDULE_LOCK:The namespace schedule lock was not granted (deadlock victim or cancelled).', 1;
        END

    -- Read under the schedule lock, which every write of a definition takes: a pass cancels nothing once a registration
    -- has made the definition Active again.
    SET @retention_seconds = (
        SELECT jd.retention_seconds_effective
        FROM {{schema}}.definitions jd
        WHERE
            jd.definition_id = @p_definition_id
            AND jd.namespace_id = @p_namespace_id
            AND jd.definition_status_code = 240 /* DefinitionStatusCode.Retired */
    );

    -- The slice, read without holding a lock. It skips a row another transaction holds, so a pass never waits on an
    -- application's open enqueue; such a job is left as it is. The seek on pk_jobs starts every pass at its cursor, where
    -- a plan compiled for the first pass would read the table from its start. A short slice ends the drain.
    INSERT INTO @slice (
        job_id,
        parent_job_id,
        job_ref,
        namespace_id,
        tenant_id,
        definition_id,
        lineage_root_job_id,
        event_recording_code,
        lane_id)
    SELECT TOP (@p_pass_size)
        j.job_id,
        j.parent_job_id,
        j.job_ref,
        j.namespace_id,
        j.tenant_id,
        j.definition_id,
        COALESCE(j.lineage_root_job_id, j.job_id),
        j.event_recording_code,
        r.lane_id
    FROM {{schema}}.jobs j WITH (READCOMMITTEDLOCK, READPAST, FORCESEEK (pk_jobs (job_id)))
    INNER JOIN {{schema}}.jobs_state r WITH (READCOMMITTEDLOCK, READPAST) ON r.job_id = j.job_id
    WHERE
        j.namespace_id = @p_namespace_id
        AND j.definition_id = @p_definition_id
        AND j.job_id > @p_after_job_id
        AND j.job_kind_code <> 20 /* JobKindCode.Permanent */
        AND r.job_status_code IN (
            10 /* JobStatusCode.Ready */, 15 /* JobStatusCode.Blocked */, 20 /* JobStatusCode.Suspended */, 30 /* JobStatusCode.Paused */, 40 /* JobStatusCode.Idle */
        )
        AND @retention_seconds IS NOT NULL
    ORDER BY j.job_id;

    -- The slice's lanes, locked one row at a time in id order before any job row (docs/sql-internals.md, "Lane lock
    -- order").
    INSERT INTO @lanes (lane_id)
    SELECT DISTINCT s.lane_id
    FROM @slice s
    WHERE s.lane_id IS NOT NULL;

    WHILE 1 = 1
    BEGIN
        SET @lane_next = NULL;
        SELECT TOP (1) @lane_next = l.lane_id
        FROM @lanes l
        WHERE l.lane_id > @lane_cursor
        ORDER BY l.lane_id;

        IF @lane_next IS NULL
            BREAK;

        SET @lane_locked = NULL;
        SELECT @lane_locked = l.lane_id
        FROM {{schema}}.lanes l WITH (UPDLOCK, ROWLOCK)
        WHERE l.lane_id = @lane_next;

        IF @lane_locked IS NULL
            DELETE FROM @lanes WHERE lane_id = @lane_next;
        SET @lane_cursor = @lane_next;
    END;

    -- The slice's jobs still parked; Blocked is parked too, and an in-flight attempt is left to finish.
    UPDATE r
    SET
        job_status_code = 220 /* JobStatusCode.Cancelled */,
        next_run_at_utc = NULL,
        leased_by_worker_id = NULL,
        lease_expires_at_utc = NULL,
        retention_until_utc = DATEADD(SECOND, @retention_seconds, @now),
        modified_at_utc = @now,
        version = r.version + 1
    OUTPUT INSERTED.job_id, INSERTED.execution_number
        INTO @cancelled (job_id, execution_number)
    FROM {{schema}}.jobs_state r WITH (FORCESEEK)
    INNER JOIN @slice p ON p.job_id = r.job_id
    WHERE
        r.job_status_code IN (
            10 /* JobStatusCode.Ready */, 15 /* JobStatusCode.Blocked */, 20 /* JobStatusCode.Suspended */, 30 /* JobStatusCode.Paused */, 40 /* JobStatusCode.Idle */
        )
        -- A laned job is cancelled here only in a lane locked above.
        AND (p.lane_id IS NULL OR p.lane_id IN (SELECT l.lane_id FROM @lanes l));

    -- A cancelled charged root's outstanding firing settles with it.
    UPDATE cp
    SET
        checkpoint_status_code = 220 /* CheckpointStatusCode.Cancelled */,
        execution_number = NULL,
        modified_at_utc = @now,
        version = cp.version + 1
    OUTPUT INSERTED.job_id INTO @settled (job_id)
    FROM {{schema}}.checkpoints cp WITH (FORCESEEK)
    INNER JOIN @cancelled c ON c.job_id = cp.job_id
    WHERE
        cp.checkpoint_kind_code = 60 /* CheckpointKindCode.Firing */
        AND cp.checkpoint_name = 'sys.firing'
        AND cp.checkpoint_status_code = 10 /* CheckpointStatusCode.Pending */;

    -- Each envelope settled above releases its schedule's capacity. The retire exhausted the schedule, so no admission
    -- waits for the release.
    UPDATE st
    SET
        outstanding_count = st.outstanding_count - c.settled,
        modified_at_utc = @now,
        version = st.version + 1
    FROM {{schema}}.schedules_state st WITH (FORCESEEK)
    INNER JOIN (
        SELECT j.schedule_id, COUNT(*) AS settled
        FROM @settled x
        INNER JOIN {{schema}}.jobs j WITH (FORCESEEK) ON j.job_id = x.job_id
        WHERE j.schedule_id IS NOT NULL
        GROUP BY j.schedule_id
    ) c ON c.schedule_id = st.schedule_id;

    INSERT INTO {{schema}}.events (
        event_code,
        created_at_utc,
        namespace_id,
        entity_code,
        entity_id,
        definition_id,
        tenant_id,
        lineage_root_job_id,
        execution_number,
        event_message,
        actor,
        details_format_id,
        details)
    SELECT
        8 /* EventCode.JobCancelled */,
        @now,
        p.namespace_id,
        4 /* EntityCode.Job */,
        p.job_id,
        p.definition_id,
        p.tenant_id,
        p.lineage_root_job_id,
        c.execution_number,
        @p_event_message,
        @p_actor,
        @p_details_format_id,
        @p_details
    FROM @cancelled c
    INNER JOIN @slice p ON p.job_id = c.job_id
    WHERE p.event_recording_code = 20 /* EventRecordingCode.Audit */;

    -- Once the slice's parked jobs are cancelled, each locked lane hands on to its first unfinished member by position
    -- if that member is Blocked and no member runs. A member of the retired definition handed on here is cancelled by a
    -- later pass, or by a claim once its worker has heard of the retire.
    INSERT INTO @heads (job_id)
    SELECT h.job_id
    FROM @lanes l
    CROSS APPLY (
        SELECT TOP (1) m.job_id, m.job_status_code
        FROM {{schema}}.jobs_state m WITH (INDEX (ix_jobs_state_lane), FORCESEEK)
        WHERE
            m.lane_id = l.lane_id
            AND m.lane_id IS NOT NULL
            AND m.job_status_code IN (
                10 /* JobStatusCode.Ready */, 15 /* JobStatusCode.Blocked */, 20 /* JobStatusCode.Suspended */,
                30 /* JobStatusCode.Paused */, 50 /* JobStatusCode.Executing */
            )
        ORDER BY m.lane_position
    ) h
    WHERE
        h.job_status_code = 15 /* JobStatusCode.Blocked */
        AND NOT EXISTS (
            SELECT 1
            FROM {{schema}}.jobs_state o WITH (INDEX (ix_jobs_state_lane), FORCESEEK)
            WHERE
                o.lane_id = l.lane_id
                AND o.lane_id IS NOT NULL
                AND o.job_status_code IN (
                    10 /* JobStatusCode.Ready */, 20 /* JobStatusCode.Suspended */,
                    50 /* JobStatusCode.Executing */
                )
        );

    UPDATE r
    SET
        job_status_code = 10 /* JobStatusCode.Ready */,
        next_run_at_utc = CASE WHEN r.next_run_at_utc > @now THEN r.next_run_at_utc ELSE @now END,
        modified_at_utc = @now,
        version = r.version + 1
    FROM {{schema}}.jobs_state r WITH (FORCESEEK)
    INNER JOIN @heads h ON h.job_id = r.job_id
    WHERE r.job_status_code = 15 /* JobStatusCode.Blocked */;
    SET @promoted = @@ROWCOUNT;

    SELECT
        (SELECT CASE WHEN COUNT(*) = @p_pass_size THEN MAX(s.job_id) END FROM @slice s) AS next_after_job_id,
        c.job_id,
        p.parent_job_id,
        p.job_ref,
        CAST(CASE WHEN @promoted > 0 THEN 1 ELSE 0 END AS BIT) AS lane_promoted
    FROM (SELECT 1 AS one) q
    LEFT JOIN (@cancelled c INNER JOIN @slice p ON p.job_id = c.job_id) ON 1 = 1;

    IF @entry_trancount = 0
        COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF @entry_trancount = 0 AND XACT_STATE() <> 0
        ROLLBACK TRANSACTION;
    THROW;
END CATCH;
