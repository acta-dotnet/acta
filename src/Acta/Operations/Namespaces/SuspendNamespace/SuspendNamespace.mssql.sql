SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @entry_trancount INT = @@TRANCOUNT;
DECLARE @now DATETIME2(7) = SYSUTCDATETIME();
DECLARE @namespace_id INT, @status TINYINT, @version BIGINT;
DECLARE @lock_result INT, @lock_resource NVARCHAR(255);

BEGIN TRY
    IF @entry_trancount = 0
        BEGIN TRANSACTION;

    /* The namespace's schedule lock, exclusive, before the row lock (docs/sql-internals.md, "Schedule lock"), so an
       admission or a manual firing that read the namespace Active lands before the suspension or, after it, admits
       nothing. */
    /* The row locked after it is the one the lock names; a name the lookup found no row for is NotFound, even when a
       worker has created it since. */
    SELECT @namespace_id = n.namespace_id
    FROM {{schema}}.namespaces n
    WHERE n.namespace_name = @p_namespace_name;

    IF @namespace_id IS NOT NULL
        BEGIN
            SET @lock_resource = N'{{schema}}.schedules.' + CAST(@namespace_id AS NVARCHAR(12));
            EXEC @lock_result = sys.sp_getapplock @lock_resource, 'Exclusive', 'Transaction', -1;
            IF @lock_result < 0
                THROW 51205, 'ACTA:SCHEDULE_LOCK:The namespace schedule lock was not granted (deadlock victim or cancelled).', 1;

            SELECT @status = n.namespace_status_code, @version = n.version
            FROM {{schema}}.namespaces n WITH (UPDLOCK, ROWLOCK)
            WHERE n.namespace_id = @namespace_id;
        END

    -- The name's row is suspended and audited only when it is not suspended yet.
    IF @namespace_id IS NOT NULL AND @status <> 20 /* NamespaceStatus.Suspended */
    BEGIN
        UPDATE {{schema}}.namespaces
        SET namespace_status_code = 20 /* NamespaceStatus.Suspended */, modified_at_utc = @now, version = version + 1
        WHERE namespace_id = @namespace_id;
        SET @version = @version + 1;

        INSERT INTO {{schema}}.events (
            event_code, created_at_utc, namespace_id,
            entity_code, entity_id,
            event_message, actor, details_format_id, details
        )
        VALUES (
            29 /* EventCode.NamespaceSuspended */, @now, @namespace_id,
            5 /* EntityKind.Namespace */, @namespace_id,
            @p_event_message, @p_actor, @p_details_format_id, @p_details
        );
    END;

    SELECT
        CAST(
            CASE
                WHEN @namespace_id IS NULL THEN 2 /* ControlAction.NotFound */
                WHEN @status = 20 /* NamespaceStatus.Suspended */ THEN 6 /* ControlAction.AlreadyInState */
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
