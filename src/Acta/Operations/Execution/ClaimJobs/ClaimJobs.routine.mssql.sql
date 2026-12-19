CREATE OR ALTER PROCEDURE {{schema}}.claim_jobs
    @p_namespace_id INT,
    @p_leased_by_worker_id INT,
    @p_claim_limit INT,
    @p_lease_ttl_seconds INT,
    @p_excluded_definition_ids NVARCHAR(MAX) = NULL,
    @p_claim_from_utc DATETIME2(3) = NULL,
    @p_claim_from_priority TINYINT = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @entry_trancount INT = @@TRANCOUNT;
    BEGIN TRY
        IF @entry_trancount = 0
            BEGIN TRANSACTION;

        DECLARE @now DATETIME2(7) = SYSUTCDATETIME();
        DECLARE @lease_expires DATETIME2(3) = DATEADD(SECOND, @p_lease_ttl_seconds, @now);
        -- SQL Server compares dueness at the column's DATETIME2(3) precision: enqueue rounds next_run_at_utc up to 0.5
        -- ms into the future, so a full-precision @now can transiently see a just-enqueued row as not yet due. Rounding
        -- is monotonic, so the same-precision comparison never can.
        DECLARE @due_now DATETIME2(3) = @now;
        DECLARE @claim_from DATETIME2(3) = ISNULL(@p_claim_from_utc, CAST('0001-01-01' AS DATETIME2(3)));
        /* The watermark's band ends the scan: the claim before this one never reached a band below it
           (docs/sql-internals.md, "Claim watermark"). NULL seeks every band. */
        /* On SQL Server each branch tests it against variables alone, a startup filter, so a band below it never seeks. */
        DECLARE @lowest_band TINYINT = ISNULL(@p_claim_from_priority, 0);

        /* Rolling-deploy exclusion: the definitions this worker already bounced for want of a handler. A healthy fleet
           has none, and a healthy claim never reaches the jobs lookup. */
        /* SQL Server takes them as JSON array text, expanded once here so neither the claim nor the horizon pays for
           OPENJSON per row, and counted via @@ROWCOUNT so the empty set short-circuits. */
        DECLARE @excluded TABLE (definition_id INT NOT NULL PRIMARY KEY);
        DECLARE @excluded_count INT = 0;
        IF @p_excluded_definition_ids IS NOT NULL
            BEGIN
                INSERT INTO @excluded (definition_id)
                SELECT CAST(value AS INT) FROM OPENJSON(@p_excluded_definition_ids);
                SET @excluded_count = @@ROWCOUNT;
            END;

        /* SQL Server takes no claim lock: READPAST passes the rows another claim holds, and a turn only made its
           sessions queue. */
        DECLARE @candidates TABLE (job_id BIGINT NOT NULL PRIMARY KEY);
        DECLARE
            @band_realtime TINYINT = 100 /* JobPriority.Realtime */,
            @band_critical TINYINT = 90 /* JobPriority.Critical */,
            @band_high TINYINT = 70 /* JobPriority.High */,
            @band_normal TINYINT = 50 /* JobPriority.Normal */,
            @band_bulk TINYINT = 10 /* JobPriority.Bulk */;

        /* Pure claim-index scan on ix_jobs_state_claim_ready via the denormalized namespace; concurrency-key admission
           is executor-owned (lock store) after the start CAS, and the one jobs lookup is the exclusion below. */
        /* The scan seeks each band, leaves it at its first row not yet due, and returns priority order without a sort. */
        /* SQL Server seeks each band in a TOP of its own, joined by UNION ALL in descending priority order: under MAXDOP
           1, Concatenation + outer TOP pulls bands lazily and stops as soon as @p_claim_limit rows are locked. */
        INSERT INTO @candidates (job_id)
        SELECT TOP (@p_claim_limit) c.job_id
        FROM (
            SELECT job_id
            FROM (
                SELECT TOP (@p_claim_limit) r.job_id
                FROM {{schema}}.jobs_state r WITH (READPAST, UPDLOCK, ROWLOCK, READCOMMITTEDLOCK)
                WHERE
                    r.namespace_id = @p_namespace_id
                    AND r.job_priority_code = @band_realtime
                    AND @band_realtime >= @lowest_band
                    /* ix_jobs_state_claim_ready's filter restated whole: a partial index is matched only against top-level
                       AND-terms. Ready always carries its due instant (ck_jobs_state_ready_due); a Suspended NULL never comes due. */
                    /* On SQL Server each band's branch restates it. */
                    AND r.job_status_code IN (10 /* JobStatus.Ready */, 20 /* JobStatus.Suspended */)
                    AND r.next_run_at_utc IS NOT NULL
                    AND r.next_run_at_utc <= @due_now
                    -- The worker's watermark starts each band's scan past the dead entries earlier claims left at its head
                    -- (docs/sql-internals.md, "Claim watermark"); NULL scans from the head.
                    AND r.next_run_at_utc >= @claim_from
                    AND (
                        @excluded_count = 0
                        OR NOT EXISTS (
                            SELECT 1
                            FROM {{schema}}.jobs j
                            WHERE j.job_id = r.job_id AND j.definition_id IN (SELECT e.definition_id FROM @excluded e)
                        )
                    )
                ORDER BY r.next_run_at_utc ASC, r.job_id ASC
            ) b100
            UNION ALL
            SELECT job_id
            FROM (
                SELECT TOP (@p_claim_limit) r.job_id
                FROM {{schema}}.jobs_state r WITH (READPAST, UPDLOCK, ROWLOCK, READCOMMITTEDLOCK)
                WHERE
                    r.namespace_id = @p_namespace_id
                    AND r.job_priority_code = @band_critical
                    AND @band_critical >= @lowest_band
                    AND r.job_status_code IN (10 /* JobStatus.Ready */, 20 /* JobStatus.Suspended */)
                    AND r.next_run_at_utc IS NOT NULL
                    AND r.next_run_at_utc <= @due_now
                    AND r.next_run_at_utc >= @claim_from
                    AND (
                        @excluded_count = 0
                        OR NOT EXISTS (
                            SELECT 1
                            FROM {{schema}}.jobs j
                            WHERE j.job_id = r.job_id AND j.definition_id IN (SELECT e.definition_id FROM @excluded e)
                        )
                    )
                ORDER BY r.next_run_at_utc ASC, r.job_id ASC
            ) b90
            UNION ALL
            SELECT job_id
            FROM (
                SELECT TOP (@p_claim_limit) r.job_id
                FROM {{schema}}.jobs_state r WITH (READPAST, UPDLOCK, ROWLOCK, READCOMMITTEDLOCK)
                WHERE
                    r.namespace_id = @p_namespace_id
                    AND r.job_priority_code = @band_high
                    AND @band_high >= @lowest_band
                    AND r.job_status_code IN (10 /* JobStatus.Ready */, 20 /* JobStatus.Suspended */)
                    AND r.next_run_at_utc IS NOT NULL
                    AND r.next_run_at_utc <= @due_now
                    AND r.next_run_at_utc >= @claim_from
                    AND (
                        @excluded_count = 0
                        OR NOT EXISTS (
                            SELECT 1
                            FROM {{schema}}.jobs j
                            WHERE j.job_id = r.job_id AND j.definition_id IN (SELECT e.definition_id FROM @excluded e)
                        )
                    )
                ORDER BY r.next_run_at_utc ASC, r.job_id ASC
            ) b70
            UNION ALL
            SELECT job_id
            FROM (
                SELECT TOP (@p_claim_limit) r.job_id
                FROM {{schema}}.jobs_state r WITH (READPAST, UPDLOCK, ROWLOCK, READCOMMITTEDLOCK)
                WHERE
                    r.namespace_id = @p_namespace_id
                    AND r.job_priority_code = @band_normal
                    AND @band_normal >= @lowest_band
                    AND r.job_status_code IN (10 /* JobStatus.Ready */, 20 /* JobStatus.Suspended */)
                    AND r.next_run_at_utc IS NOT NULL
                    AND r.next_run_at_utc <= @due_now
                    AND r.next_run_at_utc >= @claim_from
                    AND (
                        @excluded_count = 0
                        OR NOT EXISTS (
                            SELECT 1
                            FROM {{schema}}.jobs j
                            WHERE j.job_id = r.job_id AND j.definition_id IN (SELECT e.definition_id FROM @excluded e)
                        )
                    )
                ORDER BY r.next_run_at_utc ASC, r.job_id ASC
            ) b50
            UNION ALL
            SELECT job_id
            FROM (
                SELECT TOP (@p_claim_limit) r.job_id
                FROM {{schema}}.jobs_state r WITH (READPAST, UPDLOCK, ROWLOCK, READCOMMITTEDLOCK)
                WHERE
                    r.namespace_id = @p_namespace_id
                    AND r.job_priority_code = @band_bulk
                    AND @band_bulk >= @lowest_band
                    AND r.job_status_code IN (10 /* JobStatus.Ready */, 20 /* JobStatus.Suspended */)
                    AND r.next_run_at_utc IS NOT NULL
                    AND r.next_run_at_utc <= @due_now
                    AND r.next_run_at_utc >= @claim_from
                    AND (
                        @excluded_count = 0
                        OR NOT EXISTS (
                            SELECT 1
                            FROM {{schema}}.jobs j
                            WHERE j.job_id = r.job_id AND j.definition_id IN (SELECT e.definition_id FROM @excluded e)
                        )
                    )
                ORDER BY r.next_run_at_utc ASC, r.job_id ASC
            ) b10
        ) c
        OPTION (MAXDOP 1);

        DECLARE @candidate_count INT = @@ROWCOUNT;

        -- SQL Server holds only the updated scalar state columns in tempdb and streams jobs.input directly from jobs
        -- below.
        DECLARE @updated TABLE (
            job_id BIGINT NOT NULL PRIMARY KEY,
            lane_id BIGINT NULL,
            job_priority_code TINYINT NOT NULL,
            next_run_at_utc DATETIME2(3) NULL,
            execution_number BIGINT NOT NULL,
            failure_count INT NOT NULL
        );
        DECLARE @claimed_count INT = 0;

        IF @candidate_count > 0
            BEGIN
                UPDATE r
                SET
                    job_status_code = 50 /* JobStatus.Executing */,
                    execution_number = r.execution_number + 1,
                    leased_by_worker_id = @p_leased_by_worker_id,
                    lease_expires_at_utc = @lease_expires,
                    result_format_id = 0 /* JobPayloadFormat.None */,
                    result = NULL,
                    modified_at_utc = @now,
                    version = r.version + 1
                OUTPUT
                    INSERTED.job_id,
                    INSERTED.lane_id,
                    INSERTED.job_priority_code,
                    INSERTED.next_run_at_utc,
                    INSERTED.execution_number,
                    INSERTED.failure_count
                INTO @updated (job_id, lane_id, job_priority_code, next_run_at_utc, execution_number, failure_count)
                -- FORCESEEK keeps this update on a key seek instead of a lock-escalating scan of jobs_state. READPAST skips any
                -- candidate a concurrent verb holds instead of inverting lock order.
                FROM @candidates c
                INNER JOIN {{schema}}.jobs_state r WITH (INDEX (pk_jobs_state), FORCESEEK, UPDLOCK, ROWLOCK, READPAST) ON r.job_id = c.job_id
                OPTION (FORCE ORDER, LOOP JOIN);

                SET @claimed_count = @@ROWCOUNT;
            END;

        IF @claimed_count > 0
            BEGIN
                SELECT
                    u.job_id,
                    j.job_ref,
                    j.job_kind_code,
                    j.definition_id,
                    j.parent_job_id,
                    j.tenant_id,
                    j.correlation_key,
                    j.concurrency_key,
                    j.input_format_id,
                    j.input,
                    j.event_recording_code,
                    u.lane_id,
                    u.job_priority_code,
                    u.next_run_at_utc,
                    u.execution_number,
                    u.failure_count,
                    j.created_at_utc,
                    -- The claim instant, where the wait the execution records ends.
                    @now AS db_now,
                    CAST(NULL AS DATETIME2(3)) AS next_ready_at_utc
                FROM @updated u
                INNER JOIN {{schema}}.jobs j WITH (FORCESEEK) ON j.job_id = u.job_id
                ORDER BY u.job_id
                OPTION (FORCE ORDER, LOOP JOIN);
            END
        ELSE
            BEGIN
                SELECT
                    CAST(NULL AS BIGINT) AS job_id,
                    CAST(NULL AS UNIQUEIDENTIFIER) AS job_ref,
                    CAST(NULL AS TINYINT) AS job_kind_code,
                    CAST(NULL AS INT) AS definition_id,
                    CAST(NULL AS BIGINT) AS parent_job_id,
                    CAST(NULL AS INT) AS tenant_id,
                    CAST(NULL AS NVARCHAR(128)) AS correlation_key,
                    CAST(NULL AS NVARCHAR(128)) AS concurrency_key,
                    CAST(NULL AS TINYINT) AS input_format_id,
                    CAST(NULL AS VARBINARY(MAX)) AS input,
                    CAST(NULL AS TINYINT) AS event_recording_code,
                    CAST(NULL AS BIGINT) AS lane_id,
                    CAST(NULL AS TINYINT) AS job_priority_code,
                    CAST(NULL AS DATETIME2(3)) AS next_run_at_utc,
                    CAST(NULL AS BIGINT) AS execution_number,
                    CAST(NULL AS INT) AS failure_count,
                    CAST(NULL AS DATETIME2(3)) AS created_at_utc,
                    @now AS db_now,
                    /* The earliest head across the bands: each band's first index row is its earliest instant. */
                    /* On SQL Server a row another transaction holds is skipped, so an application's open enqueue never holds up an
                       idle claim. */
                    (
                        SELECT MIN(head.next_run_at_utc)
                        FROM (
                            VALUES
                                (@band_realtime),
                                (@band_critical),
                                (@band_high),
                                (@band_normal),
                                (@band_bulk)
                        ) b (job_priority_code)
                        CROSS APPLY (
                            SELECT TOP (1) r.next_run_at_utc
                            FROM {{schema}}.jobs_state r WITH (READCOMMITTEDLOCK, READPAST)
                            WHERE
                                r.namespace_id = @p_namespace_id
                                AND r.job_priority_code = b.job_priority_code
                                AND r.job_status_code IN (10 /* JobStatus.Ready */, 20 /* JobStatus.Suspended */)
                                AND r.next_run_at_utc IS NOT NULL
                                -- Excluded rows are invisible to this worker's horizon too: a horizon at or before now is what tells the caller
                                -- to retry at the anti-spin floor, so counting rows this worker will never claim would spin it.
                                AND (
                                    @excluded_count = 0
                                    OR NOT EXISTS (
                                        SELECT 1
                                        FROM {{schema}}.jobs j
                                        WHERE j.job_id = r.job_id AND j.definition_id IN (SELECT e.definition_id FROM @excluded e)
                                    )
                                )
                            ORDER BY r.next_run_at_utc ASC
                        ) head
                    ) AS next_ready_at_utc;
            END;

        IF @entry_trancount = 0
            COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF @entry_trancount = 0 AND XACT_STATE() <> 0
            ROLLBACK TRANSACTION;
        THROW;
    END CATCH;
END;
