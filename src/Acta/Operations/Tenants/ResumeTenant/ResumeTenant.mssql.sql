SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @entry_trancount INT = @@TRANCOUNT;
DECLARE @now DATETIME2(7) = SYSUTCDATETIME();
DECLARE @tenant_id INT, @status TINYINT, @version BIGINT;
DECLARE @lock_result INT, @lock_resource NVARCHAR(255);

BEGIN TRY
    IF @entry_trancount = 0
        BEGIN TRANSACTION;

    SELECT @tenant_id = t.tenant_id
    FROM {{schema}}.tenants t WITH (FORCESEEK (ux_tenants_name (tenant_name)))
    WHERE t.tenant_name = @p_tenant_name;

    DECLARE @locks TABLE (namespace_id INT NOT NULL PRIMARY KEY);
    IF @tenant_id IS NOT NULL
        BEGIN
            /* The schedule lock of every namespace holding a schedule for this tenant, exclusive, in id order, before the
               tenant row and the schedules_state rows (docs/sql-internals.md, "Schedule lock"), so concurrent admissions
               cannot deadlock. */
            /* namespaces.namespace_id is immutable; NOLOCK avoids waiting on another namespace's row lock. */
            INSERT INTO @locks (namespace_id)
            SELECT DISTINCT s.namespace_id
            FROM {{schema}}.namespaces n WITH (NOLOCK)
            INNER JOIN {{schema}}.schedules s WITH (FORCESEEK (ix_schedules_tenant (namespace_id, tenant_id)))
                ON s.namespace_id = n.namespace_id AND s.tenant_id = @tenant_id;

            DECLARE @ns INT = (SELECT MIN(l.namespace_id) FROM @locks l);
            WHILE @ns IS NOT NULL
                BEGIN
                    SET @lock_resource = N'{{schema}}.schedules.' + CAST(@ns AS NVARCHAR(12));
                    EXEC @lock_result = sys.sp_getapplock @lock_resource, 'Exclusive', 'Transaction', -1;
                    IF @lock_result < 0
                        THROW 51205, 'ACTA:SCHEDULE_LOCK:The namespace schedule lock was not granted (deadlock victim or cancelled).', 1;
                    SET @ns = (SELECT MIN(l.namespace_id) FROM @locks l WHERE l.namespace_id > @ns);
                END;

            SELECT @status = t.tenant_status_code, @version = t.version
            FROM {{schema}}.tenants t WITH (UPDLOCK, ROWLOCK, FORCESEEK)
            WHERE t.tenant_id = @tenant_id;
        END;

    -- The tenant's row is resumed and audited, and its parked schedules unparked into ix_schedules_state_due, only
    -- when it is not active yet.
    IF @tenant_id IS NOT NULL AND @status <> 10 /* TenantStatus.Active */
        BEGIN
            UPDATE {{schema}}.tenants
            SET tenant_status_code = 10 /* TenantStatus.Active */, modified_at_utc = @now, version = version + 1
            WHERE tenant_id = @tenant_id;
            SET @version = @version + 1;

            -- The audit row belongs to the sys namespace the baseline seeds (id 1) and names the tenant.
            INSERT INTO {{schema}}.events (
                event_code, created_at_utc, namespace_id,
                entity_code, entity_id,
                event_message, actor, details_format_id, details
            )
            VALUES (
                44 /* EventCode.TenantResumed */, @now, 1,
                6 /* EntityKind.Tenant */, @tenant_id,
                @p_event_message, @p_actor, @p_details_format_id, @p_details
            );

            DECLARE @unpark TABLE (schedule_id INT NOT NULL PRIMARY KEY);
            INSERT INTO @unpark (schedule_id)
            SELECT s.schedule_id
            FROM @locks l
            INNER JOIN {{schema}}.schedules s WITH (FORCESEEK (ix_schedules_tenant (namespace_id, tenant_id)))
                ON s.namespace_id = l.namespace_id AND s.tenant_id = @tenant_id;

            UPDATE st
            SET
                next_evaluation_at_utc = CASE
                    WHEN s.schedule_status_code = 30 /* ScheduleStatus.Paused */
                        THEN s.paused_until_utc
                    WHEN st.evaluation_status_code IN (
                        20 /* ScheduleEvaluationStatus.WaitingForCapacity */,
                        50 /* ScheduleEvaluationStatus.JobUnavailable */,
                        60 /* ScheduleEvaluationStatus.Resumed */
                    )
                        THEN @now
                    ELSE st.next_occurrence_at_utc
                END,
                version = st.version + 1,
                modified_at_utc = @now
            FROM {{schema}}.schedules_state st WITH (FORCESEEK)
            INNER JOIN @unpark u ON u.schedule_id = st.schedule_id
            INNER JOIN {{schema}}.schedules s WITH (FORCESEEK) ON s.schedule_id = st.schedule_id
            INNER JOIN {{schema}}.definitions d WITH (FORCESEEK) ON d.definition_id = s.definition_id
            WHERE
                d.definition_status_code <> 240 /* DefinitionStatus.Retired */
                AND st.next_evaluation_at_utc IS NULL
                AND (
                    (s.schedule_status_code = 30 /* ScheduleStatus.Paused */ AND s.paused_until_utc IS NOT NULL)
                    OR (
                        s.schedule_status_code = 10 /* ScheduleStatus.Active */
                        AND st.next_occurrence_at_utc IS NOT NULL
                        AND st.evaluation_status_code <> 30 /* ScheduleEvaluationStatus.Exhausted */
                    )
                );
        END;

    SELECT
        CAST(
            CASE
                WHEN @tenant_id IS NULL THEN 2 /* ControlAction.NotFound */
                WHEN @status = 10 /* TenantStatus.Active */ THEN 6 /* ControlAction.AlreadyInState */
                ELSE 1 /* ControlAction.Applied */
            END AS SMALLINT
        ) AS action,
        @version AS version;

    IF @entry_trancount = 0
        COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF @entry_trancount = 0 AND XACT_STATE() <> 0
        ROLLBACK TRANSACTION;
    THROW;
END CATCH;
