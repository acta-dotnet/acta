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

    -- The tenant's row is suspended and audited, and its schedules parked out of ix_schedules_state_due, only when
    -- it is not suspended yet.
    IF @tenant_id IS NOT NULL AND @status <> 20 /* TenantStatus.Suspended */
        BEGIN
            UPDATE {{schema}}.tenants
            SET tenant_status_code = 20 /* TenantStatus.Suspended */, modified_at_utc = @now, version = version + 1
            WHERE tenant_id = @tenant_id;
            SET @version = @version + 1;

            -- The audit row belongs to the sys namespace the baseline seeds (id 1) and names the tenant.
            INSERT INTO {{schema}}.events (
                event_code, created_at_utc, namespace_id,
                entity_code, entity_id,
                event_message, actor, details_format_id, details
            )
            VALUES (
                45 /* EventCode.TenantSuspended */, @now, 1,
                6 /* EntityKind.Tenant */, @tenant_id,
                @p_event_message, @p_actor, @p_details_format_id, @p_details
            );

            DECLARE @park TABLE (schedule_id INT NOT NULL PRIMARY KEY);
            INSERT INTO @park (schedule_id)
            SELECT s.schedule_id
            FROM @locks l
            INNER JOIN {{schema}}.schedules s WITH (FORCESEEK (ix_schedules_tenant (namespace_id, tenant_id)))
                ON s.namespace_id = l.namespace_id AND s.tenant_id = @tenant_id;

            UPDATE st
            SET
                next_evaluation_at_utc = NULL,
                version = st.version + 1,
                modified_at_utc = @now
            FROM {{schema}}.schedules_state st WITH (FORCESEEK)
            INNER JOIN @park p ON p.schedule_id = st.schedule_id
            WHERE st.next_evaluation_at_utc IS NOT NULL;
        END;

    SELECT
        CAST(
            CASE
                WHEN @tenant_id IS NULL THEN 2 /* ControlAction.NotFound */
                WHEN @status = 20 /* TenantStatus.Suspended */ THEN 6 /* ControlAction.AlreadyInState */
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
