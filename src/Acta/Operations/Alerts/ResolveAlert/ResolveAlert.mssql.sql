SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @entry_trancount INT = @@TRANCOUNT;
BEGIN TRY
    IF @entry_trancount = 0
        BEGIN TRANSACTION;

    DECLARE @now DATETIME2(3) = SYSUTCDATETIME();
    DECLARE
        @namespace_id INT, @alert_id BIGINT, @job_id BIGINT,
        @ack DATETIME2(7), @resolved DATETIME2(7),
        @definition_id INT, @tenant_id INT, @lineage_root_job_id BIGINT;

    -- Optional execution fence: lock jobs_state before alerts (unified lock order jobs_state -> jobs -> alerts).
    IF @p_execution_number IS NOT NULL
        AND NOT EXISTS (
            SELECT 1
            FROM {{schema}}.jobs_state WITH (UPDLOCK, ROWLOCK)
            WHERE
                job_id = @p_job_id
                AND job_status_code = 50 /* JobStatus.Executing */
                AND execution_number = @p_execution_number
                AND leased_by_worker_id = @p_leased_by_worker_id
        )
        THROW 50012, 'ACTA:EXECUTION_FENCED:resolve_alert: the job is no longer executing this attempt.', 1;

    -- The id from ux_alerts_ref alone, then the row by primary key (docs/sql-internals.md, "Alert lock order").
    SELECT @alert_id = a.alert_id
    FROM {{schema}}.alerts a WITH (FORCESEEK (ux_alerts_ref (alert_ref)))
    WHERE a.alert_ref = @p_alert_ref;

    SELECT
        @namespace_id = a.namespace_id,
        @job_id = a.job_id,
        @ack = a.acknowledged_at_utc,
        @resolved = a.resolved_at_utc
    FROM {{schema}}.alerts a WITH (UPDLOCK, ROWLOCK, FORCESEEK (pk_alerts (alert_id)))
    WHERE a.alert_id = @alert_id;

    IF @namespace_id IS NULL
        BEGIN

            SELECT
                CAST(2 /* ControlAction.NotFound */ AS TINYINT) AS action,
                CAST(NULL AS DATETIME2(7)) AS acknowledged_at_utc,
                CAST(NULL AS DATETIME2(7)) AS resolved_at_utc;
            GOTO Finish;
        END;

    -- A second resolve keeps the first instant and audits nothing.
    IF @resolved IS NOT NULL
        BEGIN

            SELECT
                CAST(1 /* ControlAction.Applied */ AS TINYINT) AS action,
                @ack AS acknowledged_at_utc,
                @resolved AS resolved_at_utc;
            GOTO Finish;
        END;

    SELECT
        @definition_id = j.definition_id,
        @tenant_id = j.tenant_id,
        @lineage_root_job_id = j.lineage_root_job_id
    FROM {{schema}}.jobs j
    WHERE j.job_id = @job_id;

    SET @resolved = @now;

    UPDATE {{schema}}.alerts
    SET
        resolved_at_utc = @resolved,
        -- Same settlement as the automatic resolve: a queued notification for a condition an operator declared cleared
        -- is cancelled, and an already-settled status stands as the record of what the send did.
        delivery_status_code = CASE
            WHEN delivery_status_code IN (10 /* AlertDeliveryStatus.Pending */, 20 /* AlertDeliveryStatus.Retrying */)
                THEN 150 /* AlertDeliveryStatus.Suppressed */
            ELSE delivery_status_code
        END,
        retry_after_utc = NULL,
        modified_at_utc = @now,
        version = version + 1
    WHERE alert_id = @alert_id;

    INSERT INTO {{schema}}.events (
        event_code, created_at_utc, namespace_id,
        entity_code, entity_id,
        definition_id, tenant_id, lineage_root_job_id,
        event_message, actor, details_format_id, details
    )
    VALUES (
        2 /* EventCode.AlertResolved */, @now, @namespace_id,
        1 /* EntityKind.Alert */, @alert_id,
        @definition_id, @tenant_id, COALESCE(@lineage_root_job_id, @job_id),
        @p_event_message, @p_actor, @p_details_format_id, @p_details
    );

    SELECT
        CAST(1 /* ControlAction.Applied */ AS TINYINT) AS action,
        @ack AS acknowledged_at_utc,
        @resolved AS resolved_at_utc;

Finish:

    IF @entry_trancount = 0
        COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF @entry_trancount = 0 AND XACT_STATE() <> 0
        ROLLBACK TRANSACTION;
    THROW;
END CATCH;
