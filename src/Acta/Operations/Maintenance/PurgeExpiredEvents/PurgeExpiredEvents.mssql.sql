SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @entry_trancount INT = @@TRANCOUNT;
BEGIN TRY
    IF @entry_trancount = 0
        BEGIN TRANSACTION;

    -- A forced seek on pk_events compiles only against DATETIME2(3).
    DECLARE @cutoff_utc DATETIME2(3) = @p_cutoff_utc;
    DECLARE @after_utc DATETIME2(3) = @p_after_created_utc;
    DECLARE @event_del TABLE (
        created_at_utc DATETIME2(3) NOT NULL,
        event_id BIGINT NOT NULL,
        PRIMARY KEY (created_at_utc, event_id)
    );
    DECLARE @protected_jobs TABLE (job_id BIGINT NOT NULL PRIMARY KEY);
    IF @p_protected_job_ids IS NOT NULL
        INSERT INTO @protected_jobs (job_id)
        SELECT DISTINCT p.job_id
        FROM OPENJSON(@p_protected_job_ids) WITH (job_id BIGINT '$.job_id') p;

    /* A batch reads on from the position its pass gives, so no batch reads the index entries an earlier one deleted. */
    /* The position is in pk_events order (namespace_id, created_at_utc, event_id), so each delete seeks pk_events
       directly. */
    INSERT INTO @event_del (created_at_utc, event_id)
    SELECT TOP (@p_batch_size) e.created_at_utc, e.event_id
    FROM {{schema}}.events e WITH (ROWLOCK, UPDLOCK, READPAST, FORCESEEK (pk_events (namespace_id, created_at_utc)))
    WHERE
        e.namespace_id = @p_namespace_id
        AND e.created_at_utc < @cutoff_utc
        AND e.created_at_utc >= @after_utc
        AND (e.created_at_utc > @after_utc OR e.event_id > @p_after_event_id)
        AND (
            @p_protected_job_ids IS NULL
            OR e.entity_code <> 4 /* EntityKind.Job */
            OR NOT EXISTS (SELECT 1 FROM @protected_jobs p WHERE p.job_id = e.entity_id)
        )
        /* The event of a timed-out wait that ended a job stays while the job stays as it ended: a restart reads in it
           which wait to reopen. Its details are searched as bytes and never decoded, so a row whose details are not text
           cannot fail the pass. */
        AND NOT (
            e.entity_code = 4 /* EntityKind.Job */
            AND e.event_code IN (13 /* EventCode.JobFailed */, 8 /* EventCode.JobCancelled */)
            AND ISNULL(CASE WHEN e.details_format_id = 1 /* JobPayloadFormat.Json */ THEN CHARINDEX(CAST('"wait-timed-out"' AS VARBINARY(16)), e.details) END, 0) > 0
            AND EXISTS (
                SELECT 1
                FROM {{schema}}.jobs_state r WITH (FORCESEEK)
                WHERE
                    r.job_id = e.entity_id
                    AND r.execution_number = e.execution_number
                    AND r.job_status_code IN (200 /* JobStatus.Failed */, 220 /* JobStatus.Cancelled */)
            )
        )
    ORDER BY e.created_at_utc, e.event_id;
    DELETE e
    FROM {{schema}}.events e WITH (ROWLOCK, FORCESEEK (pk_events (namespace_id, created_at_utc, event_id)))
    INNER JOIN @event_del d
        ON e.namespace_id = @p_namespace_id
        AND e.created_at_utc = d.created_at_utc
        AND e.event_id = d.event_id;

    SELECT
        (SELECT COUNT(*) FROM @event_del) AS deleted_count,
        COALESCE(l.created_at_utc, @after_utc) AS last_created_utc,
        COALESCE(l.event_id, @p_after_event_id) AS last_event_id
    FROM (SELECT 1 AS one) o
    LEFT JOIN (SELECT TOP (1) d.created_at_utc, d.event_id FROM @event_del d ORDER BY d.created_at_utc DESC, d.event_id DESC) l ON 1 = 1;

    IF @entry_trancount = 0
        COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF @entry_trancount = 0 AND XACT_STATE() <> 0
        ROLLBACK TRANSACTION;
    THROW;
END CATCH;
