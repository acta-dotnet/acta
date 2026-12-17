SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @entry_trancount INT = @@TRANCOUNT;
BEGIN TRY
    IF @entry_trancount = 0
        BEGIN TRANSACTION;

    DECLARE @now DATETIME2(7) = SYSUTCDATETIME();
    DECLARE @found BIT = 0, @unchanged BIT = 0, @status TINYINT, @paused DATETIME2(7), @next DATETIME2(7), @version BIGINT;
    DECLARE @ns INT, @def INT, @tenant INT, @slot BIGINT, @lineage BIGINT, @en BIGINT, @state_lock INT;
    DECLARE @lock_result INT, @lock_resource NVARCHAR(255);

    -- The namespace's schedule lock, shared, before any row lock (docs/sql-internals.md, "Schedule lock"), so the
    -- reads below see a retire or registration that committed.
    SELECT
        @lock_resource = N'{{schema}}.schedules.' + CAST(js.namespace_id AS NVARCHAR(12)),
        @slot = js.job_id
    FROM {{schema}}.schedules js
    WHERE js.schedule_id = @p_schedule_id;

    IF @lock_resource IS NOT NULL
        BEGIN
            EXEC @lock_result = sys.sp_getapplock @lock_resource, 'Shared', 'Transaction', -1;
            IF @lock_result < 0
                THROW 51205, 'ACTA:SCHEDULE_LOCK:The namespace schedule lock was not granted (deadlock victim or cancelled).', 1;
        END

    -- Lock order: the slot's jobs_state row, then schedules_state, then schedules (docs/sql-internals.md, "Schedule
    -- lock").
    SELECT @en = r.execution_number
    FROM {{schema}}.jobs_state r WITH (UPDLOCK, ROWLOCK)
    WHERE r.job_id = @slot;

    SELECT @state_lock = st.schedule_id
    FROM {{schema}}.schedules_state st WITH (UPDLOCK, ROWLOCK, FORCESEEK)
    WHERE st.schedule_id = @p_schedule_id;

    -- A pause of a schedule already paused until the same instant changes nothing and records nothing.
    SELECT
        @found = 1,
        @unchanged = CASE
            WHEN js.schedule_status_code = 30 /* ScheduleStatus.Paused */
                AND (js.paused_until_utc = @p_paused_until_utc OR (js.paused_until_utc IS NULL AND @p_paused_until_utc IS NULL))
                THEN 1
            ELSE 0
        END
    FROM {{schema}}.schedules js WITH (UPDLOCK, ROWLOCK)
    INNER JOIN {{schema}}.definitions d ON d.definition_id = js.definition_id
    WHERE
        js.schedule_id = @p_schedule_id
        AND js.schedule_status_code <> 240 /* ScheduleStatus.Orphaned */
        AND d.definition_status_code <> 240 /* DefinitionStatus.Retired */;

    IF @found = 0
        BEGIN

            SELECT
                CAST(2 /* ControlAction.NotFound */ AS TINYINT) AS action,
                CAST(NULL AS TINYINT) AS status,
                CAST(NULL AS DATETIME2(7)) AS paused_until_utc,
                CAST(NULL AS DATETIME2(7)) AS next_occurrence_at_utc,
                CAST(NULL AS BIGINT) AS version;
            GOTO Finish;
        END;

    IF @unchanged = 1
        BEGIN
            SELECT
                CAST(6 /* ControlAction.AlreadyInState */ AS TINYINT) AS action,
                js.schedule_status_code AS status,
                js.paused_until_utc,
                st.next_occurrence_at_utc,
                js.version AS version
            FROM {{schema}}.schedules js
            INNER JOIN {{schema}}.schedules_state st ON st.schedule_id = js.schedule_id
            WHERE js.schedule_id = @p_schedule_id;
            GOTO Finish;
        END;

    SELECT
        @ns = js.namespace_id,
        @def = js.definition_id,
        @tenant = COALESCE(j.tenant_id, js.tenant_id),
        @lineage = COALESCE(j.lineage_root_job_id, j.job_id)
    FROM {{schema}}.schedules js
    LEFT JOIN {{schema}}.jobs j ON j.job_id = js.job_id
    WHERE js.schedule_id = @p_schedule_id;

    UPDATE {{schema}}.schedules_state
    SET
        next_evaluation_at_utc = @p_paused_until_utc,
        version = version + 1,
        modified_at_utc = @now
    WHERE schedule_id = @p_schedule_id;

    UPDATE {{schema}}.schedules
    SET
        schedule_status_code = 30 /* ScheduleStatus.Paused */,
        paused_until_utc = @p_paused_until_utc,
        pause_message = @p_pause_message,
        modified_at_utc = @now,
        version = version + 1
    WHERE schedule_id = @p_schedule_id;

    SELECT
        @status = js.schedule_status_code,
        @paused = js.paused_until_utc,
        @next = st.next_occurrence_at_utc,
        @version = js.version
    FROM {{schema}}.schedules js
    INNER JOIN {{schema}}.schedules_state st ON st.schedule_id = js.schedule_id
    WHERE js.schedule_id = @p_schedule_id;


    -- Recorded against the slot, or against the definition when the schedule has none.
    INSERT INTO {{schema}}.events (
        event_code, created_at_utc, namespace_id,
        entity_code, entity_id,
        definition_id, tenant_id, lineage_root_job_id,
        execution_number,
        event_message, actor, details_format_id, details
    )
    VALUES (
        37 /* EventCode.SchedulePaused */, @now, @ns,
        CASE WHEN @slot IS NULL THEN 3 /* EntityKind.Definition */ ELSE 4 /* EntityKind.Job */ END, COALESCE(@slot, @def),
        @def, @tenant, @lineage,
        @en,
        @p_event_message, @p_actor, @p_details_format_id, @p_details
    );

    SELECT
        CAST(1 /* ControlAction.Applied */ AS TINYINT) AS action,
        @status AS status,
        @paused AS paused_until_utc,
        @next AS next_occurrence_at_utc,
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
