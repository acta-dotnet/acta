SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @entry_trancount INT = @@TRANCOUNT;
BEGIN TRY
    IF @entry_trancount = 0
        BEGIN TRANSACTION;

    DECLARE @now DATETIME2(7) = SYSUTCDATETIME();
    DECLARE @lease_expires DATETIME2(3) = DATEADD(SECOND, @p_lease_ttl_seconds, @now);
    /* Dueness compares at the column's DATETIME2(3) precision: enqueue rounds next_run_at_utc up to
       0.5 ms into the future, so a full-precision @now can transiently see a just-enqueued row as
       not yet due. Rounding is monotonic, so the same-precision comparison never can. */
    DECLARE @due_now DATETIME2(3) = @now;

    DECLARE
        @claimed TABLE
        (
            job_id BIGINT NOT NULL PRIMARY KEY,
            job_ref UNIQUEIDENTIFIER NOT NULL,
            job_kind_code TINYINT NOT NULL,
            definition_id INT NOT NULL,
            parent_job_id BIGINT NULL,
            tenant_id INT NULL,
            correlation_key NVARCHAR(64) COLLATE Latin1_General_100_BIN2_UTF8 NULL,
            concurrency_key NVARCHAR(128) COLLATE Latin1_General_100_BIN2_UTF8 NULL,
            input_format_id TINYINT NOT NULL,
            input VARBINARY(MAX) NULL,
            event_recording_code TINYINT NOT NULL,
            lane_id BIGINT NULL,
            job_priority_code TINYINT NOT NULL,
            next_run_at_utc DATETIME2(3) NULL,
            execution_number BIGINT NOT NULL,
            failure_count INT NOT NULL,
            created_at_utc DATETIME2(3) NOT NULL
        );

    WITH candidates AS (
        /* claim_jobs' due test: a Ready row always carries its due instant (ck_jobs_state_ready_due), and a
           Suspended row with a NULL instant is an unbounded wait that never comes due. */
        SELECT r.job_id
        FROM {{schema}}.jobs_state r WITH (READPAST, UPDLOCK, ROWLOCK, READCOMMITTEDLOCK)
        WHERE
            r.job_id = @p_job_id
            AND r.namespace_id = @p_namespace_id
            AND r.job_status_code IN (10 /* JobStatusCode.Ready */, 20 /* JobStatusCode.Suspended */)
            AND r.next_run_at_utc IS NOT NULL
            AND r.next_run_at_utc <= @due_now
    )

    UPDATE r
    SET
        job_status_code = 50 /* JobStatusCode.Executing */,
        execution_number = r.execution_number + 1,
        leased_by_worker_id = @p_leased_by_worker_id,
        lease_expires_at_utc = @lease_expires,
        result_format_id = 0 /* JobPayloadFormat.None */,
        result = NULL,
        modified_at_utc = @now,
        version = r.version + 1
    OUTPUT
        INSERTED.job_id, j.job_ref, j.job_kind_code, j.definition_id, j.parent_job_id, j.tenant_id,
        j.correlation_key, j.concurrency_key, j.input_format_id, j.input, j.event_recording_code,
        INSERTED.lane_id, INSERTED.job_priority_code, INSERTED.next_run_at_utc, INSERTED.execution_number,
        INSERTED.failure_count, j.created_at_utc
    INTO
        @claimed (
            job_id, job_ref, job_kind_code, definition_id, parent_job_id, tenant_id, correlation_key,
            concurrency_key, input_format_id, input, event_recording_code, lane_id, job_priority_code, next_run_at_utc,
            execution_number, failure_count, created_at_utc
        )
    -- FORCESEEK keeps this update on a key seek instead of a lock-escalating scan of jobs_state. The seek above holds
    -- claim-index keys, so READPAST skips a row a verb holds instead of waiting for it, which would invert the lock
    -- order (docs/sql-internals.md); a skipped candidate is simply not claimed.
    FROM {{schema}}.jobs_state r WITH (INDEX (pk_jobs_state), FORCESEEK, UPDLOCK, ROWLOCK, READPAST)
    INNER JOIN candidates c ON c.job_id = r.job_id
    INNER JOIN {{schema}}.jobs j ON j.job_id = r.job_id;

    SELECT
        job_id,
        job_ref,
        job_kind_code,
        definition_id,
        parent_job_id,
        tenant_id,
        correlation_key,
        concurrency_key,
        input_format_id,
        input,
        event_recording_code,
        lane_id,
        job_priority_code,
        next_run_at_utc,
        execution_number,
        failure_count,
        created_at_utc,
        /* The claim instant, where the wait the execution records ends. */
        @now AS db_now
    FROM @claimed;

    IF @entry_trancount = 0
        COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF @entry_trancount = 0 AND XACT_STATE() <> 0
        ROLLBACK TRANSACTION;
    THROW;
END CATCH;
