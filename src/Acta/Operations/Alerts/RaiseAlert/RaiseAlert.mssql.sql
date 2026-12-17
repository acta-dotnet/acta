SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @entry_trancount INT = @@TRANCOUNT;
BEGIN TRY
    IF @entry_trancount = 0
        BEGIN TRANSACTION;

    DECLARE @now DATETIME2(7) = SYSUTCDATETIME();

    -- An unknown namespace or job, or a superseded execution fence, is refused before anything is written.
    DECLARE @v_ns INT = (
        SELECT namespace_id FROM {{schema}}.namespaces
        WHERE namespace_name = @p_namespace_name
    );
    IF @v_ns IS NULL
        THROW 50000, 'raise_alert: unknown namespace', 1;

    -- A fenced raise locks its jobs_state row first: the lock order is jobs_state, jobs, alerts
    -- (docs/sql-internals.md, "Job lock order" and "Alert lock order"), so a handler's raise cannot invert against a
    -- cancel, a pause, a purge or an input update.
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
        THROW 50012, 'ACTA:EXECUTION_FENCED:raise_alert: the job is no longer executing this attempt.', 1;

    -- The job row is locked after jobs_state and before any of its alert rows, as retention's job sweep and
    -- resolve_alerts lock it (docs/sql-internals.md, "Alert lock order"), so a raise waits out a delete of its job
    -- rather than deadlocking with it or landing an alert on the deleted job.
    DECLARE @v_job_ref UNIQUEIDENTIFIER;
    SELECT @v_job_ref = job_ref
    FROM {{schema}}.jobs WITH (UPDLOCK, ROWLOCK)
    WHERE job_id = @p_job_id;

    IF @p_job_id IS NOT NULL AND @v_job_ref IS NULL
        THROW 50007, 'ACTA:ALERT_UNKNOWN_JOB:raise_alert: unknown job id', 1;

    IF @p_deduplication_key IS NULL
        BEGIN
            INSERT INTO {{schema}}.alerts (
                namespace_id, alert_ref, job_id, job_ref,
                alert_severity_code, alert_kind_code, title, alert_message, channel_name,
                deduplication_key, occurrence_count, last_projected_execution_number,
                delivery_status_code, retry_count,
                created_at_utc, modified_at_utc, version
            )
            VALUES (
                @v_ns, @p_alert_ref, @p_job_id, @v_job_ref,
                @p_alert_severity_code, @p_alert_kind_code, @p_title, @p_alert_message, @p_channel_name,
                NULL, 1, @p_source_execution_number,
                @p_delivery_status_code, 0,
                @now, @now, 0
            );
            SELECT 1, @p_source_execution_number, @p_alert_ref;
            GOTO Finish;
        END

    DECLARE @updated TABLE (
        occurrence_count INT NOT NULL, last_projected_execution_number BIGINT NULL, alert_ref UNIQUEIDENTIFIER NOT NULL
    );

    -- The identity's one OPEN row absorbs the repeat and a resolved one is left for the insert arm below. The seek is
    -- pinned to the index every alert deleter locks first (docs/sql-internals.md, "Alert lock order"), and the ghost
    -- guard holds back a replay any resolved row of the identity already absorbed.
    UPDATE ja
    SET
        job_id = @p_job_id,
        job_ref = @v_job_ref,
        alert_severity_code = @p_alert_severity_code,
        alert_kind_code = @p_alert_kind_code,
        title = @p_title,
        alert_message = @p_alert_message,
        channel_name = @p_channel_name,
        occurrence_count = ja.occurrence_count + 1,
        last_projected_execution_number = COALESCE(@p_source_execution_number, ja.last_projected_execution_number),
        -- A repeat at a higher severity is sent as a first send is; any other repeat leaves the delivery as it stands.
        delivery_status_code = CASE WHEN @p_alert_severity_code > ja.alert_severity_code THEN @p_delivery_status_code ELSE ja.delivery_status_code END,
        retry_count = CASE WHEN @p_alert_severity_code > ja.alert_severity_code THEN 0 ELSE ja.retry_count END,
        retry_after_utc = CASE WHEN @p_alert_severity_code > ja.alert_severity_code THEN NULL ELSE ja.retry_after_utc END,
        modified_at_utc = @now,
        version = ja.version + 1
    OUTPUT INSERTED.occurrence_count, INSERTED.last_projected_execution_number, INSERTED.alert_ref INTO @updated
    FROM {{schema}}.alerts AS ja WITH (UPDLOCK, FORCESEEK (ix_alerts_deduplication_key_identity (namespace_id, deduplication_key)))
    WHERE
        ja.namespace_id = @v_ns
        AND ja.deduplication_key = @p_deduplication_key
        AND ja.resolved_at_utc IS NULL
        AND (
            @p_source_execution_number IS NULL
            OR ja.last_projected_execution_number IS NULL
            OR @p_source_execution_number > ja.last_projected_execution_number
        )
        -- Ghost guard: a failure replayed after its incident closed must not open one behind the events this identity
        -- has already absorbed, which is why it compares against every row of the identity, not just an open one.
        AND NOT EXISTS (
            SELECT 1
            FROM {{schema}}.alerts AS g WITH (FORCESEEK (ix_alerts_deduplication_key_identity (namespace_id, deduplication_key)))
            WHERE
                g.namespace_id = @v_ns
                AND g.deduplication_key = @p_deduplication_key
                AND g.last_projected_execution_number >= @p_source_execution_number
        );

    IF NOT EXISTS (SELECT 1 FROM @updated)
        BEGIN
            -- No open row took it. The insert opens a fresh incident unless a row of this identity is already marked at
            -- or past this event (the ghost guard), as an open row that held a replay back is. An open row another raise
            -- committed after the update looked fails the insert on ux_alerts_deduplication_key, and the retry joins it.
            INSERT INTO {{schema}}.alerts (
                namespace_id, alert_ref, job_id, job_ref,
                alert_severity_code, alert_kind_code, title, alert_message, channel_name,
                deduplication_key, occurrence_count, last_projected_execution_number,
                delivery_status_code, retry_count,
                created_at_utc, modified_at_utc, version
            )
            OUTPUT INSERTED.occurrence_count, INSERTED.last_projected_execution_number, INSERTED.alert_ref INTO @updated
            SELECT
                @v_ns, @p_alert_ref, @p_job_id, @v_job_ref,
                @p_alert_severity_code, @p_alert_kind_code, @p_title, @p_alert_message, @p_channel_name,
                @p_deduplication_key, 1, @p_source_execution_number,
                @p_delivery_status_code, 0,
                @now, @now, 0
            -- Reads the whole identity, resolved rows included, through the same index: unpinned, a locking read can
            -- range over other identities' rows through ix_alerts_delivery_due and hold that key while it waits for
            -- a row a purge is deleting.
            WHERE NOT EXISTS (
                SELECT 1
                FROM {{schema}}.alerts AS g WITH (FORCESEEK (ix_alerts_deduplication_key_identity (namespace_id, deduplication_key)))
                WHERE
                    g.namespace_id = @v_ns
                    AND g.deduplication_key = @p_deduplication_key
                    AND g.last_projected_execution_number >= @p_source_execution_number
            );

            IF NOT EXISTS (SELECT 1 FROM @updated)
                BEGIN
                    /* Nothing written: a replay-held update or a ghost-blocked insert, so the row read here has already absorbed
                       this event or a newer one. */
                    /* The identity's open row, else its newest by stamp and then by mark, which only grows, is the incident the
                       raise wrote or the one a guard held the write back on, so its count and mark let the caller re-assert only the
                       escalation this event earned. */
                    INSERT INTO @updated (occurrence_count, last_projected_execution_number, alert_ref)
                    SELECT TOP (1) ja.occurrence_count, ja.last_projected_execution_number, ja.alert_ref
                    FROM {{schema}}.alerts AS ja WITH (FORCESEEK (ix_alerts_deduplication_key_identity (namespace_id, deduplication_key)))
                    WHERE
                        ja.namespace_id = @v_ns
                        AND ja.deduplication_key = @p_deduplication_key
                    ORDER BY
                        CASE WHEN ja.resolved_at_utc IS NULL THEN 0 ELSE 1 END,
                        ja.created_at_utc DESC,
                        ja.last_projected_execution_number DESC,
                        ja.alert_id DESC;
                END
        END

    SELECT TOP (1) occurrence_count, last_projected_execution_number, alert_ref FROM @updated;

Finish:

    IF @entry_trancount = 0
        COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF @entry_trancount = 0 AND XACT_STATE() <> 0
        ROLLBACK TRANSACTION;
    -- Another raise opened this identity's incident first: retried like a deadlock, the call joins that incident.
    IF ERROR_NUMBER() IN (2601, 2627) AND ERROR_MESSAGE() LIKE N'%''ux[_]alerts[_]deduplication[_]key''%'
        THROW 51205, 'ACTA:ALERT_RACE:Another transaction opened the alert identity first.', 1;
    THROW;
END CATCH;
