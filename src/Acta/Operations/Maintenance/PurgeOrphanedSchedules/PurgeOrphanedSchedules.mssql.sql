SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @entry_trancount INT = @@TRANCOUNT;
BEGIN TRY
    IF @entry_trancount = 0
        BEGIN TRANSACTION;

    DECLARE @cutoff_utc DATETIME2(3) = @p_cutoff_utc;
    DECLARE @lock_result INT;
    DECLARE @lock_resource NVARCHAR(255) = N'{{schema}}.schedules.' + CAST(@p_namespace_id AS NVARCHAR(12));
    DECLARE @schedule_del TABLE (schedule_id INT NOT NULL PRIMARY KEY);

    -- The namespace's schedule lock, exclusive, before any row lock (docs/sql-internals.md, "Schedule lock").
    EXEC @lock_result = sys.sp_getapplock @lock_resource, 'Exclusive', 'Transaction', -1;
    IF @lock_result < 0
        THROW 51205, 'ACTA:SCHEDULE_LOCK:The namespace schedule lock was not granted (deadlock victim or cancelled).', 1;

    INSERT INTO @schedule_del (schedule_id)
    SELECT TOP (@p_batch_size) s.schedule_id
    FROM {{schema}}.schedules s
    INNER JOIN {{schema}}.schedules_state st WITH (FORCESEEK (pk_schedules_state (schedule_id))) ON st.schedule_id = s.schedule_id
    INNER JOIN {{schema}}.definitions d WITH (FORCESEEK (pk_definitions (definition_id))) ON d.definition_id = s.definition_id
    WHERE
        s.namespace_id = @p_namespace_id
        AND s.job_id IS NULL
        AND (
            s.schedule_status_code = 240 /* ScheduleStatusCode.Orphaned */
            OR d.definition_status_code = 240 /* DefinitionStatusCode.Retired */
        )
        AND st.outstanding_count = 0
        AND s.modified_at_utc < @cutoff_utc
        AND st.modified_at_utc < @cutoff_utc
    ORDER BY s.schedule_id;

    DELETE st FROM {{schema}}.schedules_state st WITH (FORCESEEK (pk_schedules_state (schedule_id)))
    INNER JOIN @schedule_del k ON k.schedule_id = st.schedule_id;

    DELETE s FROM {{schema}}.schedules s WITH (FORCESEEK (pk_schedules (schedule_id)))
    INNER JOIN @schedule_del k ON k.schedule_id = s.schedule_id;

    SELECT (SELECT COUNT(*) FROM @schedule_del) AS deleted_count;

    IF @entry_trancount = 0
        COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF @entry_trancount = 0 AND XACT_STATE() <> 0
        ROLLBACK TRANSACTION;
    THROW;
END CATCH;
