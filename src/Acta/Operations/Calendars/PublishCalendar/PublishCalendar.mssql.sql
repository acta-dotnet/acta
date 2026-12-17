SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @entry_trancount INT = @@TRANCOUNT;
BEGIN TRY
    IF @entry_trancount = 0
        BEGIN TRANSACTION;

    DECLARE @now DATETIME2(7) = SYSUTCDATETIME();
    DECLARE @lock_result INT;
    DECLARE @lock_resource NVARCHAR(255);

    DECLARE @rows TABLE (
        schedule_id INT NOT NULL PRIMARY KEY,
        expected_version BIGINT NOT NULL,
        expected_state_version BIGINT NOT NULL,
        next_occurrence_at_utc DATETIME2(7) NULL,
        retimed_details NVARCHAR(MAX) NULL,
        skipped_details NVARCHAR(MAX) NULL
    );
    INSERT INTO @rows
    SELECT
        r.schedule_id, r.expected_version, r.expected_state_version, r.next_occurrence_at_utc, r.retimed_details, r.skipped_details
    FROM OPENJSON (@p_rows)
    WITH (
        schedule_id INT '$.schedule_id', expected_version BIGINT '$.expected_version',
        expected_state_version BIGINT '$.expected_state_version', next_occurrence_at_utc DATETIME2(7) '$.next_occurrence_at_utc',
        retimed_details NVARCHAR(MAX) '$.retimed_details', skipped_details NVARCHAR(MAX) '$.skipped_details') r;

    /* The plan was made from a snapshot: every version it read is fenced here, and a moved one, or a schedule naming
       the family that the plan never read, rejects the whole publication. A row with no retime details is one the
       plan only checks. */
    /* The schedule lock of every namespace the plan touches, exclusive, in namespace id order, before any row lock,
       as docs/sql-internals.md "Schedule lock" says: a shared calendar's schedules span namespaces. */
    DECLARE @locks TABLE (namespace_id INT NOT NULL PRIMARY KEY);
    INSERT INTO @locks (namespace_id)
    SELECT @p_namespace_id
    UNION
    SELECT s.namespace_id FROM {{schema}}.schedules s WITH (FORCESEEK) WHERE s.schedule_id IN (SELECT r.schedule_id FROM @rows r);
    DECLARE @ns INT = (SELECT MIN(l.namespace_id) FROM @locks l);
    WHILE @ns IS NOT NULL
    BEGIN
        SET @lock_resource = N'{{schema}}.schedules.' + CAST(@ns AS NVARCHAR(12));
        EXEC @lock_result = sys.sp_getapplock @lock_resource, 'Exclusive', 'Transaction', -1;
        IF @lock_result < 0
            THROW 51205, 'ACTA:SCHEDULE_LOCK:The namespace schedule lock was not granted (deadlock victim or cancelled).', 1;
        SET @ns = (SELECT MIN(l.namespace_id) FROM @locks l WHERE l.namespace_id > @ns);
    END

    -- The candidate must still be the draft the plan saw, and the family's current version the one the caller
    -- expects.
    DECLARE @candidate_id INT = (
        SELECT c.calendar_id FROM {{schema}}.calendars c WITH (UPDLOCK, HOLDLOCK)
        WHERE c.namespace_id = @p_namespace_id AND c.calendar_name = @p_calendar_name AND c.version = @p_candidate_version
          AND c.calendar_status_code = 10 /* CalendarStatus.Draft */);
    DECLARE @current_id INT = (
        SELECT c.calendar_id FROM {{schema}}.calendars c WITH (UPDLOCK, HOLDLOCK)
        WHERE c.namespace_id = @p_namespace_id AND c.calendar_name = @p_calendar_name
          AND c.calendar_status_code = 20 /* CalendarStatus.Published */);
    DECLARE @current_version INT = (SELECT c.version FROM {{schema}}.calendars c WHERE c.calendar_id = @current_id);

    DECLARE @valid BIT = 0;
    IF @candidate_id IS NOT NULL AND COALESCE(@current_version, 0) = @p_expected_current_version
        AND NOT EXISTS (
            SELECT 1
            FROM @rows r
            LEFT JOIN {{schema}}.schedules s WITH (FORCESEEK) ON s.schedule_id = r.schedule_id
            LEFT JOIN {{schema}}.schedules_state st WITH (UPDLOCK, ROWLOCK, FORCESEEK) ON st.schedule_id = r.schedule_id
            WHERE s.version IS NULL OR s.version <> r.expected_version OR st.version IS NULL OR st.version <> r.expected_state_version)
        -- A schedule naming the family that the plan never read, as a deploy adds one, rejects it too. A namespace's
        -- family binds its own schedules, sought from its definitions; a shared family's span every namespace, whose
        -- deploys wait for the sys schedule lock this publication holds.
        AND NOT EXISTS (
            SELECT 1
            FROM {{schema}}.definitions d WITH (FORCESEEK (ux_definitions_namespace_name (namespace_id)))
            INNER JOIN {{schema}}.schedules s WITH (FORCESEEK (ux_schedules_definition_name (definition_id)))
                ON s.definition_id = d.definition_id
            WHERE
                @p_namespace_id <> 1 /* NameSyntax.SystemNamespaceId */
                AND d.namespace_id = @p_namespace_id
                AND (
                    (s.expression_kind_code = 30 /* ScheduleExpressionKind.Calendar */ AND s.expression = @p_calendar_name)
                    OR s.availability_calendar_name = @p_calendar_name
                )
                AND d.definition_status_code <> 240 /* DefinitionStatus.Retired */
                AND s.schedule_id NOT IN (SELECT r.schedule_id FROM @rows r))
        AND NOT EXISTS (
            SELECT 1
            FROM {{schema}}.schedules s
            INNER JOIN {{schema}}.definitions d ON d.definition_id = s.definition_id
            WHERE
                @p_namespace_id = 1 /* NameSyntax.SystemNamespaceId */
                AND (
                    (s.expression_kind_code = 30 /* ScheduleExpressionKind.Calendar */ AND s.expression = @p_calendar_name)
                    OR s.availability_calendar_name = @p_calendar_name
                )
                AND d.definition_status_code <> 240 /* DefinitionStatus.Retired */
                AND s.schedule_id NOT IN (SELECT r.schedule_id FROM @rows r))
        SET @valid = 1;

    IF @valid = 1
    BEGIN
        UPDATE {{schema}}.calendars
        SET calendar_status_code = 150 /* CalendarStatus.Superseded */, modified_at_utc = @now
        WHERE calendar_id = @current_id;

        UPDATE {{schema}}.calendars
        SET calendar_status_code = 20 /* CalendarStatus.Published */, published_at_utc = @now, modified_at_utc = @now
        WHERE calendar_id = @candidate_id;

        /* The retime events are written before the cursor moves, as registration does, from the rows the plan carries. */
        /* Every join from here on seeks the plan's rows by key (docs/sql-internals.md, "Locking reads seek"). */
        INSERT INTO {{schema}}.events (
            event_code, created_at_utc, namespace_id,
            entity_code, entity_id,
            definition_id, tenant_id, lineage_root_job_id,
            execution_number,
            details_format_id, details
        )
        SELECT
            e.event_code, @now, s.namespace_id,
            CASE WHEN s.job_id IS NULL THEN 3 /* EntityKind.Definition */ ELSE 4 /* EntityKind.Job */ END,
            COALESCE(s.job_id, s.definition_id),
            s.definition_id, COALESCE(j.tenant_id, s.tenant_id), COALESCE(j.lineage_root_job_id, j.job_id),
            jr.execution_number,
            1 /* JobPayloadFormat.Json */, CAST(CAST(e.details AS VARCHAR(MAX)) AS VARBINARY(MAX))
        FROM @rows r
        INNER JOIN {{schema}}.schedules s WITH (FORCESEEK) ON s.schedule_id = r.schedule_id
        INNER JOIN {{schema}}.definitions d WITH (FORCESEEK) ON d.definition_id = s.definition_id
        LEFT JOIN {{schema}}.jobs j WITH (FORCESEEK) ON j.job_id = s.job_id
        LEFT JOIN {{schema}}.jobs_state jr WITH (FORCESEEK) ON jr.job_id = s.job_id
        CROSS APPLY (
            SELECT 41 /* EventCode.ScheduleSkipped */ AS event_code, r.skipped_details AS details, 1 AS ord
            UNION ALL
            SELECT 40 /* EventCode.ScheduleRetimed */, r.retimed_details, 2
        ) e
        WHERE
            e.details IS NOT NULL
            AND COALESCE(j.event_recording_code, d.event_recording_code_effective) = 20 /* EventRecording.Audit */
        ORDER BY r.schedule_id, e.ord;

        UPDATE s
        SET
            modified_at_utc = @now,
            version = s.version + 1
        FROM {{schema}}.schedules s WITH (FORCESEEK)
        INNER JOIN @rows r ON r.schedule_id = s.schedule_id
        WHERE r.retimed_details IS NOT NULL;

        -- A paused schedule stays paused and wakes at its pause's end. An orphaned one carries no retime and is not written.
        UPDATE st
        SET
            next_occurrence_at_utc = r.next_occurrence_at_utc,
            next_evaluation_at_utc = CASE
                WHEN s.schedule_status_code = 30 /* ScheduleStatus.Paused */ THEN s.paused_until_utc
                ELSE r.next_occurrence_at_utc END,
            evaluation_status_code = CASE WHEN r.next_occurrence_at_utc IS NULL THEN 30 /* ScheduleEvaluationStatus.Exhausted */ ELSE 10 /* ScheduleEvaluationStatus.Scheduled */ END,
            version = st.version + 1,
            modified_at_utc = @now
        FROM {{schema}}.schedules_state st WITH (FORCESEEK)
        INNER JOIN @rows r ON r.schedule_id = st.schedule_id
        INNER JOIN {{schema}}.schedules s WITH (FORCESEEK) ON s.schedule_id = r.schedule_id
        WHERE r.retimed_details IS NOT NULL;

        INSERT INTO {{schema}}.events (
            event_code, created_at_utc, namespace_id,
            entity_code, entity_id,
            event_message, actor, details_format_id, details
        )
        VALUES (
            5 /* EventCode.CalendarPublished */, @now, @p_namespace_id,
            2 /* EntityKind.Calendar */, @candidate_id,
            @p_event_message, @p_actor, @p_details_format_id, @p_details
        );
    END

    SELECT
        CAST(CASE WHEN @valid = 1 THEN 1 /* ControlAction.Applied */ WHEN @candidate_id IS NULL THEN 2 /* ControlAction.NotFound */ ELSE 3 /* ControlAction.Rejected */ END AS SMALLINT) AS action,
        @current_version AS current_version;

    IF @entry_trancount = 0
        COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF @entry_trancount = 0 AND XACT_STATE() <> 0
        ROLLBACK TRANSACTION;
    THROW;
END CATCH;
