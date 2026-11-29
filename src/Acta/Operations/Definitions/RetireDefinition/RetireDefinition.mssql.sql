SET NOCOUNT ON;
SET XACT_ABORT ON;

-- The retire's first transaction: the definition, its permanent job and its schedules. Its parked jobs are cancelled
-- after it, in passes (CancelDefinitionJobs).
DECLARE @entry_trancount INT = @@TRANCOUNT;
DECLARE @now DATETIME2(7) = SYSUTCDATETIME();
DECLARE @ns INT, @version BIGINT, @existing_status TINYINT, @action TINYINT;
DECLARE @slots TABLE (
    job_id BIGINT NOT NULL PRIMARY KEY,
    job_status_code TINYINT NOT NULL);
DECLARE @lock_result INT, @lock_resource NVARCHAR(255);
DECLARE @stamp DATETIME2(3);

BEGIN TRY
    IF @entry_trancount = 0
        BEGIN TRANSACTION;

    -- The namespace's schedule lock, exclusive, before any row lock (docs/sql-internals.md, "Schedule lock").
    SELECT @lock_resource = N'{{schema}}.schedules.' + CAST(jd.namespace_id AS NVARCHAR(12))
    FROM {{schema}}.definitions jd
    WHERE jd.definition_id = @p_definition_id;

    IF @lock_resource IS NOT NULL
        BEGIN
            EXEC @lock_result = sys.sp_getapplock @lock_resource, 'Exclusive', 'Transaction', -1;
            IF @lock_result < 0
                THROW 51205, 'ACTA:SCHEDULE_LOCK:The namespace schedule lock was not granted (deadlock victim or cancelled).', 1;
        END

    SELECT
        @ns = jd.namespace_id,
        @version = jd.version,
        @existing_status = jd.definition_status_code
    FROM {{schema}}.definitions jd WITH (UPDLOCK, ROWLOCK)
    WHERE jd.definition_id = @p_definition_id;

    SET @action = CASE
        WHEN @ns IS NULL THEN 2 /* DefinitionOverrideAction.NotFound */
        WHEN @version <> @p_version THEN 3 /* DefinitionOverrideAction.VersionConflict */
        ELSE 1 /* DefinitionOverrideAction.Applied */
    END;

    IF @action = 1 /* DefinitionOverrideAction.Applied */ AND @existing_status <> 240 /* DefinitionStatusCode.Retired */
    BEGIN
        -- The definitions stamp, taken after the lock (docs/sql-internals.md, "Schedule lock").
        SELECT @stamp = CASE WHEN MAX(d.modified_at_utc) >= DATEADD(millisecond, -1, SYSUTCDATETIME()) THEN DATEADD(millisecond, 1, MAX(d.modified_at_utc)) ELSE SYSUTCDATETIME() END
        FROM {{schema}}.definitions d WITH (FORCESEEK (ux_definitions_namespace_name (namespace_id)))
        WHERE d.namespace_id = @ns;
        UPDATE {{schema}}.definitions
        SET
            definition_status_code = 240 /* DefinitionStatusCode.Retired */,
            modified_at_utc = @stamp,
            version = version + 1
        WHERE definition_id = @p_definition_id;
        SET @version = @version + 1;

        /* A permanent slot is left inert, not cancelled, so a build that registers the definition again finds it
           ready to fire: a queued firing settles below and the slot returns to Idle, a paused one keeps its hold, and one
           an attempt still runs lands as it would. */
        INSERT INTO @slots (job_id, job_status_code)
        SELECT r.job_id, r.job_status_code
        FROM {{schema}}.jobs j WITH (INDEX (ux_jobs_slot), FORCESEEK)
        INNER JOIN {{schema}}.jobs_state r WITH (UPDLOCK, ROWLOCK) ON r.job_id = j.job_id
        WHERE
            j.definition_id = @p_definition_id
            AND j.job_kind_code = 20 /* JobKindCode.Permanent */
            AND r.job_status_code IN (
                10 /* JobStatusCode.Ready */, 15 /* JobStatusCode.Blocked */, 20 /* JobStatusCode.Suspended */, 30 /* JobStatusCode.Paused */
            );

        UPDATE r
        SET
            job_status_code = 40 /* JobStatusCode.Idle */,
            next_run_at_utc = NULL,
            modified_at_utc = @now,
            version = r.version + 1
        FROM {{schema}}.jobs_state r WITH (FORCESEEK)
        INNER JOIN @slots sl ON sl.job_id = r.job_id
        WHERE r.job_status_code IN (10 /* JobStatusCode.Ready */, 15 /* JobStatusCode.Blocked */, 20 /* JobStatusCode.Suspended */);

        -- The slot's outstanding firing settles with the retire. A slot holds no schedule's capacity, so no count moves.
        UPDATE cp
        SET
            checkpoint_status_code = 220 /* CheckpointStatusCode.Cancelled */,
            execution_number = NULL,
            modified_at_utc = @now,
            version = cp.version + 1
        FROM {{schema}}.checkpoints cp WITH (FORCESEEK)
        INNER JOIN @slots sl ON sl.job_id = cp.job_id
        WHERE
            cp.checkpoint_kind_code = 60 /* CheckpointKindCode.Firing */
            AND cp.checkpoint_name = 'sys.firing'
            AND cp.checkpoint_status_code = 10 /* CheckpointStatusCode.Pending */;

        UPDATE st
        SET
            next_occurrence_at_utc = NULL,

            next_evaluation_at_utc = NULL,

            evaluation_status_code = 30 /* ScheduleEvaluationStatusCode.Exhausted */,

            version = st.version + 1,
            modified_at_utc = @now
        FROM {{schema}}.schedules s
        INNER JOIN {{schema}}.schedules_state st WITH (FORCESEEK) ON st.schedule_id = s.schedule_id
        WHERE s.definition_id = @p_definition_id;

        -- The schedules lose their timing fingerprint, so a build that registers the definition again retimes them
        -- from now, as it would a changed declaration.
        UPDATE s
        SET
            timing_fingerprint = 'retired',
            modified_at_utc = @now,
            version = s.version + 1
        FROM {{schema}}.schedules s WITH (FORCESEEK (ux_schedules_definition_name (definition_id)))
        WHERE s.definition_id = @p_definition_id;

        INSERT INTO {{schema}}.events (
            event_code,
            created_at_utc,
            namespace_id,
            entity_code,
            entity_id,
            definition_id,
            event_message,
            actor,
            details_format_id,
            details)
        VALUES (
            7 /* EventCode.DefinitionRetired */,
            @now,
            @ns,
            3 /* EntityCode.Definition */,
            @p_definition_id,
            @p_definition_id,
            @p_event_message,
            @p_actor,
            @p_details_format_id,
            @p_details);
    END;

    SELECT @action AS action, @version AS version, @ns AS namespace_id;

    IF @entry_trancount = 0
        COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF @entry_trancount = 0 AND XACT_STATE() <> 0
        ROLLBACK TRANSACTION;
    THROW;
END CATCH;
