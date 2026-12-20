SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @entry_trancount INT = @@TRANCOUNT;
BEGIN TRY
    IF @entry_trancount = 0
        BEGIN TRANSACTION;

    DECLARE @now DATETIME2(7) = SYSUTCDATETIME();
    DECLARE @cutoff_utc DATETIME2(3) = @p_cutoff_utc;
    DECLARE @lock_result INT;
    DECLARE @lock_resource NVARCHAR(255) = N'{{schema}}.schedules.' + CAST(@p_namespace_id AS NVARCHAR(12));
    DECLARE @schedule_del TABLE (schedule_id INT NOT NULL PRIMARY KEY);

    -- The namespace's schedule lock, exclusive, before any row lock (docs/sql-internals.md, "Schedule lock"): the
    -- state and config rows go together, and no deploy, admission, or completion settlement can race.
    EXEC @lock_result = sys.sp_getapplock @lock_resource, 'Exclusive', 'Transaction', -1;
    IF @lock_result < 0
        THROW 51205, 'ACTA:SCHEDULE_LOCK:The namespace schedule lock was not granted (deadlock victim or cancelled).', 1;

    INSERT INTO @schedule_del (schedule_id)
    SELECT TOP (@p_batch_size) s.schedule_id
    FROM {{schema}}.definitions d WITH (FORCESEEK (ux_definitions_namespace_name (namespace_id)))
    INNER JOIN {{schema}}.schedules s WITH (FORCESEEK (ux_schedules_definition_name (definition_id))) ON s.definition_id = d.definition_id
    INNER JOIN {{schema}}.schedules_state st WITH (FORCESEEK (pk_schedules_state (schedule_id))) ON st.schedule_id = s.schedule_id
    WHERE
        d.namespace_id = @p_namespace_id
        AND s.job_id IS NULL
        AND (
            s.schedule_status_code = 240 /* ScheduleStatus.Orphaned */
            OR d.definition_status_code = 240 /* DefinitionStatus.Retired */
        )
        AND st.outstanding_count = 0
        AND s.modified_at_utc < @cutoff_utc
        AND st.modified_at_utc < @cutoff_utc
    ORDER BY s.schedule_id;

    INSERT INTO {{schema}}.events (
        event_code, created_at_utc, namespace_id,
        entity_code, entity_id,
        definition_id, tenant_id, lineage_root_job_id,
        event_message, details_format_id, details
    )
    SELECT
        38 /* EventCode.ScheduleRemoved */, @now, s.namespace_id,
        3 /* EntityKind.Definition */, s.definition_id,
        s.definition_id, s.tenant_id, NULL,
        'Purged by retention after the schedule was orphaned or its definition retired.',
        1 /* JobPayloadFormat.Json */,
        CAST('{"schedule":"' + s.schedule_name + '"}' AS VARBINARY(MAX))
    FROM @schedule_del k
    INNER JOIN {{schema}}.schedules s WITH (FORCESEEK (pk_schedules (schedule_id))) ON s.schedule_id = k.schedule_id;

    DELETE st FROM {{schema}}.schedules_state st WITH (FORCESEEK (pk_schedules_state (schedule_id)))
    INNER JOIN @schedule_del k ON k.schedule_id = st.schedule_id;

    DELETE s FROM {{schema}}.schedules s WITH (FORCESEEK (pk_schedules (schedule_id)))
    INNER JOIN @schedule_del k ON k.schedule_id = s.schedule_id
    OPTION (LOOP JOIN);

    SELECT (SELECT COUNT(*) FROM @schedule_del) AS deleted_count;

    IF @entry_trancount = 0
        COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF @entry_trancount = 0 AND XACT_STATE() <> 0
        ROLLBACK TRANSACTION;
    THROW;
END CATCH;
