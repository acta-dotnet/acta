SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @entry_trancount INT = @@TRANCOUNT;
BEGIN TRY
    IF @entry_trancount = 0
        BEGIN TRANSACTION;

    DECLARE @now DATETIME2(7) = SYSUTCDATETIME();
    DECLARE @ns_id INT = NULL;
    DECLARE @schedule_id INT = NULL;
    DECLARE @origin TINYINT = NULL;
    DECLARE @job_id BIGINT = NULL;
    DECLARE @def_id INT = NULL;
    DECLARE @tenant_id INT = NULL;
    DECLARE @version BIGINT = NULL;
    DECLARE @action TINYINT = 2 /* ControlAction.NotFound */;
    DECLARE @lock_result INT;
    DECLARE @lock_resource NVARCHAR(255);

    SELECT @ns_id = n.namespace_id
    FROM {{schema}}.namespaces n WITH (FORCESEEK (ux_namespaces_name (namespace_name)))
    WHERE n.namespace_name = @p_namespace_name;

    IF @ns_id IS NOT NULL
        BEGIN
            -- The namespace's schedule lock, exclusive, before any row lock (docs/sql-internals.md, "Schedule lock"), so
            -- removal never races with admission, settlement, pause/resume, or deploy.
            SET @lock_resource = N'{{schema}}.schedules.' + CAST(@ns_id AS NVARCHAR(12));
            EXEC @lock_result = sys.sp_getapplock @lock_resource, 'Exclusive', 'Transaction', -1;
            IF @lock_result < 0
                THROW 51205, 'ACTA:SCHEDULE_LOCK:The namespace schedule lock was not granted (deadlock victim or cancelled).', 1;

            SELECT
                @schedule_id = js.schedule_id,
                @origin = js.schedule_origin_code,
                @job_id = js.job_id,
                @def_id = js.definition_id,
                @tenant_id = js.tenant_id,
                @version = js.version
            FROM {{schema}}.definitions d WITH (FORCESEEK (ux_definitions_namespace_name (namespace_id, definition_name)))
            INNER JOIN {{schema}}.schedules js WITH (FORCESEEK (ux_schedules_definition_name (definition_id, schedule_name)))
                ON js.definition_id = d.definition_id AND js.schedule_name = @p_schedule_name
            WHERE d.namespace_id = @ns_id AND d.definition_name = @p_job_name;

            IF @schedule_id IS NOT NULL
                BEGIN
                    IF @origin <> 20 /* ScheduleOrigin.Dynamic */
                        SET @action = 3 /* ControlAction.Rejected */;
                    ELSE
                        BEGIN
                            SET @action = 1 /* ControlAction.Applied */;

                            INSERT INTO {{schema}}.events (
                                event_code, created_at_utc, namespace_id,
                                entity_code, entity_id,
                                definition_id, tenant_id, lineage_root_job_id,
                                execution_number,
                                event_message, actor, details_format_id, details
                            )
                            SELECT
                                38 /* EventCode.ScheduleRemoved */, @now, @ns_id,
                                CASE WHEN @job_id IS NULL THEN 3 /* EntityKind.Definition */ ELSE 4 /* EntityKind.Job */ END,
                                COALESCE(@job_id, @def_id),
                                @def_id, @tenant_id, COALESCE(j.lineage_root_job_id, j.job_id),
                                r.execution_number,
                                @p_event_message, @p_actor, @p_details_format_id, @p_details
                            FROM (SELECT 1 AS one) o
                            LEFT JOIN {{schema}}.jobs j WITH (FORCESEEK) ON j.job_id = @job_id
                            LEFT JOIN {{schema}}.jobs_state r WITH (FORCESEEK) ON r.job_id = @job_id;

                            DELETE st
                            FROM {{schema}}.schedules_state st WITH (FORCESEEK)
                            WHERE st.schedule_id = @schedule_id;

                            DELETE js
                            FROM {{schema}}.schedules js WITH (FORCESEEK)
                            WHERE js.schedule_id = @schedule_id;
                        END;
                END;
        END;

    SELECT
        @action AS action,
        @version AS version;

    IF @entry_trancount = 0
        COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF @entry_trancount = 0 AND XACT_STATE() <> 0
        ROLLBACK TRANSACTION;
    THROW;
END CATCH;
