CREATE OR ALTER PROCEDURE {{schema}}.complete_executions
    @p_leased_by_worker_id INT,
    @p_batch {{schema}}.complete_executions READONLY,
    @p_plain BIT = 0
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @entry_trancount INT = @@TRANCOUNT;
    BEGIN TRY
        IF @entry_trancount = 0
            BEGIN TRANSACTION;

        DECLARE @now DATETIME2(7) = SYSUTCDATETIME();
        DECLARE @locked INT, @landed INT, @lanes BIT = 0, @children BIT = 0, @waits BIT = 0, @shapes BIT = 0, @recurring BIT = 0;
        DECLARE @rows TABLE (
            job_id BIGINT NOT NULL,
            execution_number BIGINT NOT NULL,
            lane_id BIGINT NULL,
            parent_job_id BIGINT NULL,
            job_ref UNIQUEIDENTIFIER NULL,
            -- The parent's latch on a child, lowercase as every writer of it builds it: the lock below compares names byte
            -- for byte.
            latch_name AS ('sys.child.' + LOWER(REPLACE(CONVERT(CHAR(36), job_ref), '-', '')) COLLATE Latin1_General_100_BIN2_UTF8),
            schedule_id INT NULL,
            sig_state TINYINT NULL,
            sig_due DATETIME2(3) NULL,
            PRIMARY KEY (job_id, execution_number)
        );
        DECLARE @done TABLE (
            job_id BIGINT NOT NULL PRIMARY KEY,
            execution_number BIGINT NOT NULL,
            job_status_code TINYINT NOT NULL,
            -- A plain landing's namespace, which its event takes in place of a jobs read.
            namespace_id INT NULL,
            lane_id BIGINT NULL,
            parent_job_id BIGINT NULL,
            parent_released BIT NOT NULL DEFAULT 0,
            lane_promoted BIT NOT NULL DEFAULT 0,
            prior_failure_count INT NOT NULL
        );

        /* A plain batch (the binder marks one with no shape, lane, or parent) takes a short path. */
        /* SQL Server skips @rows completely and updates jobs_state directly from @p_batch. */
        /* Every completion takes the same steps, each skipped when no row needs it. */
        /* Locks: a fire's schedule lock, lanes, checkpoint locks and rows, own and parent jobs_state rows, then
           schedules_state and schedules, in key order. Every join from the batch into jobs or jobs_state seeks
           (docs/sql-internals.md, "Locking reads seek"). */
        IF @p_plain = 1
            BEGIN
                UPDATE r
                SET
                    job_status_code = CASE WHEN c.succeeded = 1 THEN 100 /* JobStatus.Succeeded */ ELSE 200 /* JobStatus.Failed */ END,
                    next_run_at_utc = NULL,
                    failure_count = COALESCE(c.failure_count, r.failure_count),
                    leased_by_worker_id = NULL,
                    lease_expires_at_utc = NULL,
                    retention_until_utc = CASE
                        WHEN c.retention_seconds IS NOT NULL THEN DATEADD(SECOND, c.retention_seconds, @now)
                        ELSE r.retention_until_utc
                    END,
                    result_format_id = c.result_format_id,
                    result = c.result,
                    modified_at_utc = @now,
                    version = r.version + 1
                OUTPUT
                    INSERTED.job_id, INSERTED.execution_number, INSERTED.job_status_code, INSERTED.namespace_id, DELETED.failure_count
                INTO @done (job_id, execution_number, job_status_code, namespace_id, prior_failure_count)
                FROM @p_batch c
                INNER JOIN {{schema}}.jobs_state r WITH (INDEX (pk_jobs_state), FORCESEEK, ROWLOCK) ON r.job_id = c.job_id
                WHERE
                    r.execution_number = c.execution_number
                    AND r.job_status_code = 50 /* JobStatus.Executing */
                    AND r.leased_by_worker_id = @p_leased_by_worker_id
                OPTION (FORCE ORDER, LOOP JOIN);
                SET @landed = @@ROWCOUNT;

                /* A plain landing's event takes the job's definition, tenant and recording from the claim, so it reads no jobs
                   row; a plain job is a root, its own lineage root. */
                /* The event is gated as the full path's below. A batch of first attempts that succeeded under the failures
                   recording, none after counted failures, has none due and skips it. */
                IF EXISTS (
                    SELECT 1
                    FROM @done d
                    INNER JOIN @p_batch c ON c.job_id = d.job_id AND c.execution_number = d.execution_number
                    WHERE
                        c.event_recording_code = 20 /* EventRecording.Audit */
                        OR c.event_code = 13 /* EventCode.JobFailed */
                        OR d.execution_number > 1
                        OR d.prior_failure_count > 0
                )
                    BEGIN
                        -- SQL Server takes the namespace's event append lock for this insert alone: its sessions would queue on
                        -- the last page of each events index, a row at a time (docs/sql-internals.md, "Event append lock").
                        DECLARE @append_lock NVARCHAR(255) =
                            N'{{schema}}.events.' + CAST((SELECT TOP (1) d.namespace_id FROM @done d) AS NVARCHAR(12));
                        DECLARE @append_lock_result INT;
                        EXEC @append_lock_result = sp_getapplock @append_lock, 'Exclusive', 'Transaction', -1;
                        IF @append_lock_result < 0
                            THROW 51205, 'ACTA:EVENT_APPEND_LOCK:The namespace event append lock was not granted (deadlock victim or cancelled).', 1;

                        INSERT INTO {{schema}}.events (
                            event_code, created_at_utc, namespace_id,
                            entity_code, entity_id,
                            definition_id, tenant_id, lineage_root_job_id,
                            worker_id, execution_number, duration_ms, wait_ms,
                            event_message, details_format_id, details
                        )
                        SELECT
                            c.event_code, @now, d.namespace_id,
                            4 /* EntityKind.Job */, d.job_id,
                            c.definition_id, c.tenant_id, d.job_id,
                            @p_leased_by_worker_id, d.execution_number, c.duration_ms, c.wait_ms,
                            c.event_message,
                            CASE WHEN c.reason IS NULL THEN 0 /* JobPayloadFormat.None */ ELSE 1 /* JobPayloadFormat.Json */ END,
                            CAST('{"reason":"' + c.reason + '"' + ISNULL(c.reason_facts, '') + '}' AS VARBINARY(MAX))
                        FROM @done d
                        INNER JOIN @p_batch c ON c.job_id = d.job_id AND c.execution_number = d.execution_number
                        WHERE
                            c.event_recording_code = 20 /* EventRecording.Audit */
                            OR (
                                c.event_recording_code = 10 /* EventRecording.Failures */
                                AND (
                                    c.event_code = 13 /* EventCode.JobFailed */
                                    OR (c.event_code = 11 /* EventCode.JobExecutionSucceeded */ AND d.prior_failure_count > 0)
                                )
                            )
                            OR (c.alerts_enabled = 1 AND c.event_code = 11 /* EventCode.JobExecutionSucceeded */ AND d.execution_number > 1);

                        EXEC sp_releaseapplock @append_lock, 'Transaction';
                    END
            END
        ELSE
            BEGIN
                INSERT INTO @rows (job_id, execution_number, lane_id, parent_job_id, job_ref, schedule_id)
                SELECT c.job_id, c.execution_number, r.lane_id, j.parent_job_id, j.job_ref, j.schedule_id
                FROM @p_batch c
                INNER JOIN {{schema}}.jobs_state r WITH (FORCESEEK) ON r.job_id = c.job_id
                INNER JOIN {{schema}}.jobs j WITH (FORCESEEK) ON j.job_id = c.job_id;

                SELECT
                    @lanes = MAX(CASE WHEN lane_id IS NOT NULL THEN 1 ELSE 0 END),
                    @children = MAX(CASE WHEN parent_job_id IS NOT NULL THEN 1 ELSE 0 END)
                FROM @rows;

                SELECT
                    @waits = MAX(CASE WHEN wait_signal_name IS NOT NULL THEN 1 ELSE 0 END),
                    @shapes = MAX(
                        CASE
                            WHEN reschedule_event_code IS NOT NULL OR handler_job_status_code IS NOT NULL OR final_job_status_code IS NOT NULL THEN 1
                            ELSE 0
                        END
                    ),
                    @recurring = MAX(CASE WHEN final_job_status_code IS NOT NULL THEN 1 ELSE 0 END)
                FROM @p_batch;
                IF EXISTS (SELECT 1 FROM @rows WHERE schedule_id IS NOT NULL)
                    SET @recurring = 1;

                -- Each fired slot's or charged root's namespace schedule lock, shared, before any other lock
                -- (docs/sql-internals.md, "Schedule lock").
                IF @recurring = 1
                    BEGIN
                        DECLARE @schedule_ns INT = (
                            SELECT MIN(r.namespace_id)
                            FROM @p_batch c
                            INNER JOIN @rows x ON x.job_id = c.job_id AND x.execution_number = c.execution_number
                            INNER JOIN {{schema}}.jobs_state r WITH (FORCESEEK) ON r.job_id = c.job_id
                            WHERE c.final_job_status_code IS NOT NULL OR x.schedule_id IS NOT NULL
                        );
                        DECLARE @schedule_lock NVARCHAR(255), @schedule_lock_result INT;
                        WHILE @schedule_ns IS NOT NULL
                            BEGIN
                                SET @schedule_lock = N'{{schema}}.schedules.' + CAST(@schedule_ns AS NVARCHAR(12));
                                EXEC @schedule_lock_result = sp_getapplock @schedule_lock, 'Shared', 'Transaction', -1;
                                IF @schedule_lock_result < 0
                                    THROW 51205, 'ACTA:SCHEDULE_LOCK:The namespace schedule lock was not granted (deadlock victim or cancelled).', 1;
                                SET @schedule_ns = (
                                    SELECT MIN(r.namespace_id)
                                    FROM @p_batch c
                                    INNER JOIN @rows x ON x.job_id = c.job_id AND x.execution_number = c.execution_number
                                    INNER JOIN {{schema}}.jobs_state r WITH (FORCESEEK) ON r.job_id = c.job_id
                                    WHERE (c.final_job_status_code IS NOT NULL OR x.schedule_id IS NOT NULL) AND r.namespace_id > @schedule_ns
                                );
                            END;
                    END

                IF @lanes = 1
                    BEGIN
                        CREATE TABLE #lanes (lane_id BIGINT NOT NULL PRIMARY KEY);
                        INSERT INTO #lanes (lane_id)
                        SELECT DISTINCT lane_id FROM @rows WHERE lane_id IS NOT NULL;

                        SELECT @locked = COUNT(*)
                        FROM #lanes x
                        INNER JOIN {{schema}}.lanes l WITH (UPDLOCK, ROWLOCK, FORCESEEK) ON l.lane_id = x.lane_id
                        OPTION (FORCE ORDER, LOOP JOIN);
                    END

                /* Each checkpoint this batch may read or write takes its own lock, as wait_job_signal and raise_job_signal name
                   it, in name order and before any checkpoint or jobs_state row (docs/sql-internals.md, "Step, checkpoint and
                   rate locks"). */
                /* That is each awaited checkpoint under both wait kinds, and each parent's latch for a child here, terminal or
                   not. */
                IF @waits = 1 OR @children = 1
                    BEGIN
                        DECLARE @checkpoint_locks TABLE (name NVARCHAR(255) COLLATE Latin1_General_100_BIN2 NOT NULL PRIMARY KEY);
                        INSERT INTO @checkpoint_locks (name)
                        SELECT CONCAT(N'{{schema}}.checkpoint:', c.job_id, N':', k.kind_code, N':', c.wait_signal_name)
                        FROM @p_batch c
                        CROSS JOIN (VALUES (20 /* CheckpointKind.Signal */), (50 /* CheckpointKind.Child */)) k (kind_code)
                        WHERE c.wait_signal_name IS NOT NULL
                        UNION
                        SELECT CONCAT(N'{{schema}}.checkpoint:', x.parent_job_id, N':50:', x.latch_name)
                        FROM @rows x
                        WHERE x.parent_job_id IS NOT NULL;
                        DECLARE @checkpoint_lock NVARCHAR(255) = (SELECT MIN(name) FROM @checkpoint_locks), @checkpoint_lock_result INT;
                        WHILE @checkpoint_lock IS NOT NULL
                            BEGIN
                                -- sp_getapplock's arguments are positional: resource, mode, owner, timeout (-1 waits like any lock).
                                EXEC @checkpoint_lock_result = sp_getapplock @checkpoint_lock, 'Exclusive', 'Transaction', -1;
                                IF @checkpoint_lock_result < 0
                                    THROW 51205, 'ACTA:CHECKPOINT_LOCK:The checkpoint lock was not granted (deadlock victim or cancelled).', 1;
                                SET @checkpoint_lock = (SELECT MIN(name) FROM @checkpoint_locks WHERE name > @checkpoint_lock);
                            END;
                    END

                /* The awaited checkpoint is the only place a wait's deadline lives, and a raise that won the race lands the job
                   Ready. */
                /* SQL Server holds its lock, which is what settles that race. Cast the NVARCHAR TVP value to UTF-8 VARCHAR on
                   the TVP side so s.checkpoint_name seeks with zero CONVERT_IMPLICIT while SqlDataRecord keeps non-ASCII UTF-8
                   signal names lossless on the TDS wire. */
                IF @waits = 1
                    UPDATE x
                    SET sig_state = COALESCE(s.checkpoint_status_code, 110 /* CheckpointStatus.Set */), sig_due = s.due_at_utc
                    FROM @rows x
                    INNER JOIN @p_batch c ON c.job_id = x.job_id AND c.execution_number = x.execution_number AND c.wait_signal_name IS NOT NULL
                    LEFT JOIN {{schema}}.checkpoints s WITH (UPDLOCK, FORCESEEK)
                        ON
                            s.job_id = x.job_id
                            AND s.checkpoint_kind_code IN (20 /* CheckpointKind.Signal */, 50 /* CheckpointKind.Child */)
                            AND s.checkpoint_name = c.wait_signal_name
                    OPTION (FORCE ORDER, LOOP JOIN);

                -- A batch with a child that can land takes its rows and those parents in one job id order: in two ordered
                -- passes, two batches that each hold a row the other needs as a parent deadlock. A row that waits or re-arms
                -- cannot land terminal, so its parent stays out of the locks.
                IF @children = 1
                    BEGIN
                        DECLARE @state_locks TABLE (job_id BIGINT NOT NULL PRIMARY KEY);
                        INSERT INTO @state_locks (job_id)
                        SELECT x.job_id
                        FROM @rows x
                        UNION
                        SELECT x.parent_job_id
                        FROM @rows x
                        INNER JOIN @p_batch c ON c.job_id = x.job_id AND c.execution_number = x.execution_number
                        WHERE x.parent_job_id IS NOT NULL AND c.wait_signal_name IS NULL AND c.reschedule_event_code IS NULL;

                        SELECT @locked = COUNT(*)
                        FROM @state_locks x
                        INNER JOIN {{schema}}.jobs_state r WITH (UPDLOCK, ROWLOCK, FORCESEEK) ON r.job_id = x.job_id
                        OPTION (FORCE ORDER, LOOP JOIN);
                    END

                /* Each completion's jobs_state row is locked by its key, in job id order. */
                /* A row that re-arms, waits, is held, or fires stays Executing and leased here and takes its status, and a fire
                   its result (ck_jobs_state_result_idle), with its next run below: it enters ix_jobs_state_claim_ready once, and
                   a consumed timer never meets ck_jobs_state_ready_due. A terminal landing clears its next run here. */
                UPDATE r
                SET
                    job_status_code = CASE WHEN s.shaped = 1 THEN r.job_status_code ELSE s.to_status END,
                    next_run_at_utc = CASE
                        WHEN s.to_status IN (100 /* JobStatus.Succeeded */, 200 /* JobStatus.Failed */, 220 /* JobStatus.Cancelled */) THEN NULL
                        ELSE r.next_run_at_utc
                    END,
                    failure_count = COALESCE(c.failure_count, r.failure_count),
                    leased_by_worker_id = CASE WHEN s.shaped = 1 THEN r.leased_by_worker_id END,
                    lease_expires_at_utc = CASE WHEN s.shaped = 1 THEN r.lease_expires_at_utc END,
                    retention_until_utc = CASE
                        WHEN
                            s.to_status IN (100 /* JobStatus.Succeeded */, 200 /* JobStatus.Failed */, 220 /* JobStatus.Cancelled */)
                            AND c.retention_seconds IS NOT NULL
                            THEN DATEADD(SECOND, c.retention_seconds, @now)
                        ELSE r.retention_until_utc
                    END,
                    result_format_id = CASE WHEN s.shaped = 1 THEN r.result_format_id ELSE c.result_format_id END,
                    result = CASE WHEN s.shaped = 1 THEN r.result ELSE c.result END,
                    modified_at_utc = @now,
                    version = r.version + 1
                OUTPUT
                    INSERTED.job_id, INSERTED.execution_number, s.to_status, x.lane_id, x.parent_job_id, DELETED.failure_count
                INTO @done (job_id, execution_number, job_status_code, lane_id, parent_job_id, prior_failure_count)
                FROM @rows x
                INNER JOIN {{schema}}.jobs_state r WITH (INDEX (pk_jobs_state), FORCESEEK, ROWLOCK) ON r.job_id = x.job_id
                INNER JOIN @p_batch c ON c.job_id = x.job_id AND c.execution_number = x.execution_number
                CROSS APPLY (
                    SELECT CASE
                        WHEN c.wait_signal_name IS NOT NULL AND x.sig_state = 110 /* CheckpointStatus.Set */ THEN 10 /* JobStatus.Ready */
                        WHEN c.wait_signal_name IS NOT NULL THEN 20 /* JobStatus.Suspended */
                        WHEN c.reschedule_event_code IS NOT NULL THEN 10 /* JobStatus.Ready */
                        WHEN c.handler_job_status_code IS NOT NULL THEN c.handler_job_status_code
                        WHEN c.final_job_status_code IS NOT NULL THEN c.final_job_status_code
                        WHEN c.succeeded = 1 THEN 100 /* JobStatus.Succeeded */
                        ELSE 200 /* JobStatus.Failed */
                    END AS to_status,
                    CASE
                        WHEN c.reschedule_event_code IS NOT NULL OR c.handler_job_status_code IS NOT NULL OR c.final_job_status_code IS NOT NULL THEN 1
                        ELSE 0
                    END AS shaped
                ) s
                WHERE
                    r.execution_number = x.execution_number
                    AND r.job_status_code = 50 /* JobStatus.Executing */
                    AND r.leased_by_worker_id = @p_leased_by_worker_id
                OPTION (FORCE ORDER);
            END;

        -- A recurring fire takes both in its own step, from the schedules as they stand after the advance.
        IF @shapes = 1
            UPDATE r
            SET
                job_status_code = d.job_status_code,
                leased_by_worker_id = NULL,
                lease_expires_at_utc = NULL,
                next_run_at_utc = CASE
                    WHEN c.wait_signal_name IS NOT NULL AND x.sig_state = 110 /* CheckpointStatus.Set */ THEN @now
                    WHEN c.wait_signal_name IS NOT NULL THEN x.sig_due
                    WHEN c.reschedule_event_code IS NOT NULL
                        THEN COALESCE(c.reschedule_resume_at_utc, DATEADD(SECOND, c.reschedule_delay_seconds, @now))
                    -- A handler's pause keeps a next run, which marks it held with its firing outstanding.
                    WHEN c.handler_job_status_code = 30 /* JobStatus.Paused */ THEN @now
                    ELSE NULL
                END
            FROM @done d
            INNER JOIN @rows x ON x.job_id = d.job_id AND x.execution_number = d.execution_number
            INNER JOIN @p_batch c ON c.job_id = d.job_id AND c.execution_number = d.execution_number
            INNER JOIN {{schema}}.jobs_state r WITH (INDEX (pk_jobs_state), FORCESEEK, ROWLOCK) ON r.job_id = d.job_id
            WHERE (c.reschedule_event_code IS NOT NULL OR c.handler_job_status_code IS NOT NULL) AND c.final_job_status_code IS NULL;

        IF @p_plain = 0
            BEGIN
            IF @recurring = 1
                BEGIN
                    -- A slot's final landing: the status the finalizer said, the lease goes, the next run is what it said (none for
                    -- Idle), and a success keeps its result.
                    UPDATE r
                    SET
                        job_status_code = d.job_status_code,
                        next_run_at_utc = c.job_next_run_at_utc,
                        leased_by_worker_id = NULL,
                        lease_expires_at_utc = NULL,
                        result_format_id = c.result_format_id,
                        result = c.result
                    FROM @done d
                    INNER JOIN @p_batch c ON c.job_id = d.job_id AND c.execution_number = d.execution_number
                    INNER JOIN {{schema}}.jobs_state r WITH (INDEX (pk_jobs_state), FORCESEEK, ROWLOCK) ON r.job_id = d.job_id
                    WHERE c.final_job_status_code IS NOT NULL;
                END

            /* The attempt's own event under the recording gate (EventRecording) plus the alert overlay, which writes a
               one-shot's success past attempt 1, since a restart zeroes the count yet the success must resolve what the
               failure opened; a recurring fire keeps the recovery rule, or every idle tick would write. */
            /* Details are fixed words and names, so the JSON needs no escaping. */
            INSERT INTO {{schema}}.events (
                event_code, created_at_utc, namespace_id,
                entity_code, entity_id,
                definition_id, tenant_id, lineage_root_job_id,
                worker_id, execution_number, duration_ms, wait_ms,
                event_message, details_format_id, details
            )
            SELECT
                c.event_code, @now, j.namespace_id,
                4 /* EntityKind.Job */, d.job_id,
                j.definition_id, j.tenant_id, COALESCE(j.lineage_root_job_id, j.job_id),
                @p_leased_by_worker_id, d.execution_number, c.duration_ms, c.wait_ms,
                -- A yield carries no sentence: the job's event below says what the job did.
                CASE WHEN c.event_code <> 12 /* EventCode.JobExecutionYielded */ THEN c.event_message END,
                CASE WHEN x.details IS NULL THEN 0 /* JobPayloadFormat.None */ ELSE 1 /* JobPayloadFormat.Json */ END,
                CAST(x.details AS VARBINARY(MAX))
            FROM @done d
            INNER JOIN @p_batch c ON c.job_id = d.job_id AND c.execution_number = d.execution_number
            INNER JOIN {{schema}}.jobs j WITH (FORCESEEK) ON j.job_id = d.job_id
            CROSS APPLY (
                SELECT CASE
                    WHEN c.event_code = 9 /* EventCode.JobExecutionFailed */
                        THEN ',"to":"' + CASE d.job_status_code
                            WHEN 10 /* JobStatus.Ready */ THEN 'ready'
                            WHEN 20 /* JobStatus.Suspended */ THEN 'suspended'
                            WHEN 30 /* JobStatus.Paused */ THEN 'paused'
                            WHEN 40 /* JobStatus.Idle */ THEN 'idle'
                        END + '"'
                    WHEN c.event_code = 12 /* EventCode.JobExecutionYielded */
                        THEN ',"outcome":"' + CASE
                            WHEN c.reschedule_event_code = 25 /* EventCode.JobSuspended */ THEN 'suspended'
                            WHEN c.reschedule_event_code = 23 /* EventCode.JobSlept */ THEN 'slept'
                            WHEN c.reschedule_event_code IS NOT NULL THEN 'rescheduled'
                            WHEN c.handler_job_status_code = 30 /* JobStatus.Paused */ THEN 'paused'
                            ELSE 'cancelled'
                        END + '"'
                END AS head
            ) h
            CROSS APPLY (
                SELECT NULLIF(CONCAT('{', STUFF(CONCAT(h.head, ',"reason":"' + c.reason + '"', c.reason_facts), 1, 1, ''), '}'), '{}') AS details
            ) x
            WHERE
                j.event_recording_code = 20 /* EventRecording.Audit */
                OR (
                    j.event_recording_code = 10 /* EventRecording.Failures */
                    AND (
                        c.event_code IN (9 /* EventCode.JobExecutionFailed */, 13 /* EventCode.JobFailed */)
                        OR (c.event_code = 11 /* EventCode.JobExecutionSucceeded */ AND d.prior_failure_count > 0)
                    )
                )
                OR (
                    c.alerts_enabled = 1
                    AND c.event_code = 11 /* EventCode.JobExecutionSucceeded */
                    AND d.execution_number > 1
                    AND c.final_job_status_code IS NULL
                );

            -- At Audit each shape also says what it did: held or cancelled a slot, re-armed, or held by its handler.
            IF @shapes = 1
                INSERT INTO {{schema}}.events (
                    event_code, created_at_utc, namespace_id,
                    entity_code, entity_id,
                    definition_id, tenant_id, lineage_root_job_id,
                    worker_id, execution_number,
                    event_message, details_format_id, details
                )
                SELECT
                    k.event_code, @now, j.namespace_id,
                    4 /* EntityKind.Job */, d.job_id,
                    j.definition_id, j.tenant_id, COALESCE(j.lineage_root_job_id, j.job_id),
                    @p_leased_by_worker_id, d.execution_number,
                    c.event_message,
                    CASE WHEN x.details IS NULL THEN 0 /* JobPayloadFormat.None */ ELSE 1 /* JobPayloadFormat.Json */ END,
                    CAST(x.details AS VARBINARY(MAX))
                FROM @done d
                INNER JOIN @p_batch c ON c.job_id = d.job_id AND c.execution_number = d.execution_number
                INNER JOIN {{schema}}.jobs j WITH (FORCESEEK) ON j.job_id = d.job_id
                CROSS APPLY (
                    VALUES
                    (
                        1,
                        -- A slot held by its handler, or cancelled by it; a settled firing needs no shape event beside the attempt's.
                        CASE c.final_job_status_code
                            WHEN 30 /* JobStatus.Paused */ THEN 16 /* EventCode.JobPaused */
                            WHEN 220 /* JobStatus.Cancelled */ THEN 8 /* EventCode.JobCancelled */
                        END
                    ),
                    (
                        2,
                        -- A wait whose signal had already arrived landed Ready and re-armed nothing.
                        CASE
                            WHEN c.reschedule_event_code IS NOT NULL AND NOT (c.wait_signal_name IS NOT NULL AND d.job_status_code = 10 /* JobStatus.Ready */)
                                THEN c.reschedule_event_code
                        END
                    ),
                    (
                        3,
                        CASE
                            WHEN c.handler_job_status_code = 220 /* JobStatus.Cancelled */ THEN 8 /* EventCode.JobCancelled */
                            WHEN c.handler_job_status_code = 30 /* JobStatus.Paused */ THEN 16 /* EventCode.JobPaused */
                        END
                    )
                ) k (ord, event_code)
                CROSS APPLY (SELECT '{"reason":"' + c.reason + '"' + ISNULL(c.reason_facts, '') + '}' AS details) x
                WHERE j.event_recording_code = 20 /* EventRecording.Audit */ AND k.event_code IS NOT NULL
                ORDER BY d.job_id, k.ord;

            -- A child that landed terminal sets its latch on the parent and wakes a Suspended parent that waits on it: only
            -- a latch that was Pending releases, so another child landing costs the parent no execution.
            IF @children = 1
                BEGIN
                    CREATE TABLE #parents (
                        parent_job_id BIGINT NOT NULL,
                        child_job_id BIGINT NOT NULL,
                        child_ref UNIQUEIDENTIFIER NOT NULL,
                        child_status TINYINT NOT NULL,
                        latch_name VARCHAR(128) COLLATE Latin1_General_100_BIN2_UTF8 NOT NULL,
                        envelope VARBINARY(MAX) NOT NULL,
                        reason VARCHAR(64) NULL,
                        event_message NVARCHAR(512) NULL,
                        latch_state TINYINT NULL,
                        parent_status TINYINT NULL,
                        parent_execution BIGINT NULL,
                        -- The latches' own key order.
                        PRIMARY KEY (parent_job_id, latch_name)
                    );

                    INSERT INTO #parents (parent_job_id, child_job_id, child_ref, child_status, latch_name, envelope, reason, event_message)
                    SELECT
                        d.parent_job_id,
                        d.job_id,
                        x.job_ref,
                        d.job_status_code,
                        x.latch_name,
                        -- The collation goes on the text before the cast, so a failure message reaches the bytes as UTF-8.
                        CAST(
                            CAST(
                                (
                                    N'{"status":' + CAST(d.job_status_code AS NVARCHAR(3))
                                    + N',"executionNumber":' + CAST(d.execution_number AS NVARCHAR(20))
                                    -- A failed landing carries its message, so the parent's outcome can say why without reading the child's
                                    -- timeline.
                                    + CASE
                                        WHEN d.job_status_code = 200 /* JobStatus.Failed */ AND c.event_message IS NOT NULL
                                            THEN N',"failureMessage":"' + STRING_ESCAPE(c.event_message, 'json') + N'"'
                                        ELSE N''
                                    END
                                    + N'}'
                                ) COLLATE Latin1_General_100_BIN2_UTF8
                                AS VARCHAR(MAX)
                            ) AS VARBINARY(MAX)
                        ),
                        c.reason,
                        /* The landing names the child as its parent named it, how it ended, and the child's own message. */
                        /* The cast caps it in UTF-16 units, which LEFT does not count under a supplementary-character collation. */
                        CAST(LEFT(
                            N'Child '
                            + COALESCE(
                                N'''' + j.idempotency_key COLLATE DATABASE_DEFAULT + N'''',
                                N'job_' + LOWER(REPLACE(CONVERT(CHAR(36), x.job_ref), '-', ''))
                            )
                            + N' '
                            + CASE d.job_status_code
                                WHEN 100 /* JobStatus.Succeeded */ THEN N'succeeded'
                                WHEN 200 /* JobStatus.Failed */ THEN N'failed'
                                ELSE N'cancelled'
                            END + COALESCE(N': ' + c.event_message, N'.'),
                            512
                        ) AS NVARCHAR(512))
                    FROM @done d
                    INNER JOIN @p_batch c ON c.job_id = d.job_id AND c.execution_number = d.execution_number
                    INNER JOIN @rows x ON x.job_id = d.job_id AND x.execution_number = d.execution_number
                    INNER JOIN {{schema}}.jobs j WITH (FORCESEEK) ON j.job_id = d.job_id
                    WHERE
                        d.parent_job_id IS NOT NULL
                        AND d.job_status_code IN (100 /* JobStatus.Succeeded */, 200 /* JobStatus.Failed */, 220 /* JobStatus.Cancelled */);

                    UPDATE p
                    SET latch_state = s.checkpoint_status_code
                    FROM #parents p
                    LEFT JOIN {{schema}}.checkpoints s WITH (UPDLOCK, FORCESEEK)
                        ON s.job_id = p.parent_job_id AND s.checkpoint_kind_code = 50 /* CheckpointKind.Child */ AND s.checkpoint_name = p.latch_name
                    OPTION (FORCE ORDER, LOOP JOIN);

                    UPDATE p
                    SET parent_status = pr.job_status_code, parent_execution = pr.execution_number
                    FROM #parents p
                    INNER JOIN {{schema}}.jobs_state pr WITH (UPDLOCK, ROWLOCK, FORCESEEK) ON pr.job_id = p.parent_job_id
                    OPTION (FORCE ORDER, LOOP JOIN);

                    /* No revival: an Expired latch already resolved the parent's wait TimedOut, so a child landing afterwards writes
                       no latch and releases no parent. The audit event still records that it happened. A parent already finished
                       takes the latch too, for a restart to read, and is not woken. */
                    /* The wait resolved under this same checkpoint lock. A parent that is gone has no status. */
                    UPDATE s
                    SET
                        checkpoint_status_code = 110 /* CheckpointStatus.Set */,
                        value_format_id = 1 /* JobPayloadFormat.Json */,
                        value = p.envelope,
                        execution_number = NULL,
                        modified_at_utc = @now,
                        version = s.version + 1
                    FROM #parents p
                    INNER JOIN {{schema}}.checkpoints s WITH (FORCESEEK)
                        ON s.job_id = p.parent_job_id AND s.checkpoint_kind_code = 50 /* CheckpointKind.Child */ AND s.checkpoint_name = p.latch_name
                    WHERE p.latch_state <> 150 /* CheckpointStatus.Expired */;

                    INSERT INTO {{schema}}.checkpoints (
                        job_id, checkpoint_kind_code, checkpoint_name, checkpoint_status_code, value_format_id, value,
                        execution_number, created_at_utc, modified_at_utc, version
                    )
                    SELECT
                        p.parent_job_id, 50 /* CheckpointKind.Child */, p.latch_name,
                        110 /* CheckpointStatus.Set */, 1 /* JobPayloadFormat.Json */, p.envelope,
                        NULL, @now, @now, 0
                    FROM #parents p
                    WHERE p.latch_state IS NULL AND p.parent_status IS NOT NULL
                    OPTION (LOOP JOIN);

                    UPDATE pr
                    SET
                        job_status_code = 10 /* JobStatus.Ready */,
                        next_run_at_utc = @now,
                        modified_at_utc = @now,
                        version = pr.version + 1
                    FROM (
                        SELECT DISTINCT parent_job_id
                        FROM #parents
                        WHERE
                            parent_status = 20 /* JobStatus.Suspended */
                            AND latch_state = 10 /* CheckpointStatus.Pending */
                    ) w
                    INNER JOIN {{schema}}.jobs_state pr WITH (INDEX (pk_jobs_state), FORCESEEK, ROWLOCK) ON pr.job_id = w.parent_job_id
                    WHERE pr.job_status_code = 20 /* JobStatus.Suspended */;

                    /* The raised event goes once per child, then the resumed event once per parent. */
                    /* The child's reason and message ride the parent's event, the message capped because it can already sit at the
                       column width. */
                    INSERT INTO {{schema}}.events (
                        event_code, created_at_utc, namespace_id,
                        entity_code, entity_id,
                        definition_id, tenant_id, lineage_root_job_id,
                        execution_number,
                        event_message, details_format_id, details
                    )
                    SELECT
                        22 /* EventCode.JobSignalRaised */, @now, pj.namespace_id,
                        4 /* EntityKind.Job */, p.parent_job_id,
                        pj.definition_id, pj.tenant_id, COALESCE(pj.lineage_root_job_id, pj.job_id),
                        p.parent_execution,
                        CASE
                            WHEN p.latch_state = 150 /* CheckpointStatus.Expired */
                                THEN CAST(LEFT(
                                    COALESCE(p.event_message + N' ', N'') + N'Child outcome not applied: the wait had already expired.',
                                    512
                                ) AS NVARCHAR(512))
                            ELSE p.event_message
                        END,
                        -- The details name the child by its ref and how it ended, beside the reason it ended with.
                        1 /* JobPayloadFormat.Json */,
                        CAST(
                            '{' + COALESCE('"reason":"' + p.reason + '",', '')
                            + '"child":"job_' + LOWER(REPLACE(CONVERT(CHAR(36), p.child_ref), '-', ''))
                            + '","status":"'
                            + CASE p.child_status
                                WHEN 100 /* JobStatus.Succeeded */ THEN 'succeeded'
                                WHEN 200 /* JobStatus.Failed */ THEN 'failed'
                                ELSE 'cancelled'
                            END
                            + '"}'
                            AS VARBINARY(MAX)
                        )
                    FROM #parents p
                    INNER JOIN {{schema}}.jobs pj WITH (FORCESEEK) ON pj.job_id = p.parent_job_id
                    WHERE pj.event_recording_code = 20 /* EventRecording.Audit */ AND p.parent_status IS NOT NULL
                    ORDER BY p.parent_job_id, p.child_job_id;

                    INSERT INTO {{schema}}.events (
                        event_code, created_at_utc, namespace_id,
                        entity_code, entity_id,
                        definition_id, tenant_id, lineage_root_job_id,
                        execution_number,
                        details_format_id, details
                    )
                    SELECT
                        20 /* EventCode.JobResumed */, @now, pj.namespace_id,
                        4 /* EntityKind.Job */, w.parent_job_id,
                        pj.definition_id, pj.tenant_id, COALESCE(pj.lineage_root_job_id, pj.job_id),
                        w.parent_execution,
                        1 /* JobPayloadFormat.Json */, CAST('{"reason":"signal-released"}' AS VARBINARY(MAX))
                    FROM (
                        SELECT DISTINCT parent_job_id, parent_execution
                        FROM #parents
                        WHERE
                            parent_status = 20 /* JobStatus.Suspended */
                            AND latch_state = 10 /* CheckpointStatus.Pending */
                    ) w
                    INNER JOIN {{schema}}.jobs pj WITH (FORCESEEK) ON pj.job_id = w.parent_job_id
                    WHERE pj.event_recording_code = 20 /* EventRecording.Audit */;

                    UPDATE d
                    SET parent_released = 1
                    FROM @done d
                    INNER JOIN #parents p ON p.child_job_id = d.job_id
                    WHERE
                        p.parent_status = 20 /* JobStatus.Suspended */
                        AND p.latch_state = 10 /* CheckpointStatus.Pending */;
                END

            IF @recurring = 1
                BEGIN
                    DECLARE @settled TABLE (job_id BIGINT NOT NULL PRIMARY KEY, schedule_id INT NULL);
                    DECLARE @wake_schedules TABLE (schedule_id INT NOT NULL PRIMARY KEY);
                    DECLARE @policy_schedules TABLE (
                        schedule_id INT NOT NULL PRIMARY KEY,
                        job_id BIGINT NOT NULL
                    );
                    DECLARE @schedule_locks TABLE (
                        schedule_id INT NOT NULL PRIMARY KEY
                    );
                    DECLARE @policy_paused TABLE (
                        schedule_id INT NOT NULL PRIMARY KEY,
                        schedule_name VARCHAR(128) COLLATE Latin1_General_100_BIN2_UTF8 NOT NULL,
                        job_id BIGINT NOT NULL
                    );

                    -- The envelope settles once: a slot's when the slot lands Idle, Failed, or Cancelled, a charged root's when the
                    -- root lands terminal.
                    UPDATE cp
                    SET
                        checkpoint_status_code = CASE
                            WHEN d.job_status_code = 220 /* JobStatus.Cancelled */ THEN 220 /* CheckpointStatus.Cancelled */
                            WHEN d.job_status_code = 200 /* JobStatus.Failed */ OR c.succeeded = 0 THEN 200 /* CheckpointStatus.Failed */
                            ELSE 100 /* CheckpointStatus.Succeeded */
                        END,
                        execution_number = c.execution_number,
                        modified_at_utc = @now,
                        version = cp.version + 1
                    OUTPUT INSERTED.job_id, j.schedule_id INTO @settled (job_id, schedule_id)
                    FROM {{schema}}.checkpoints cp WITH (FORCESEEK)
                    INNER JOIN @done d ON d.job_id = cp.job_id
                    INNER JOIN @p_batch c ON c.job_id = d.job_id AND c.execution_number = d.execution_number
                    INNER JOIN {{schema}}.jobs j WITH (FORCESEEK) ON j.job_id = d.job_id
                    WHERE
                        cp.checkpoint_kind_code = 60 /* CheckpointKind.Firing */
                        AND cp.checkpoint_name = 'sys.firing'
                        AND cp.checkpoint_status_code = 10 /* CheckpointStatus.Pending */
                        AND (
                            (j.job_kind_code = 20 /* JobKind.Permanent */ AND d.job_status_code IN (40 /* JobStatus.Idle */, 200 /* JobStatus.Failed */, 220 /* JobStatus.Cancelled */))
                            OR (j.schedule_id IS NOT NULL AND d.job_status_code IN (100 /* JobStatus.Succeeded */, 200 /* JobStatus.Failed */, 220 /* JobStatus.Cancelled */))
                        );

                    INSERT INTO @wake_schedules (schedule_id)
                    SELECT DISTINCT js.schedule_id
                    FROM @done d
                    INNER JOIN {{schema}}.jobs j WITH (FORCESEEK) ON j.job_id = d.job_id
                    INNER JOIN {{schema}}.schedules js WITH (FORCESEEK (ix_schedules_job (job_id))) ON js.job_id = d.job_id AND js.job_id IS NOT NULL
                    WHERE
                        d.job_status_code IN (40 /* JobStatus.Idle */, 200 /* JobStatus.Failed */, 220 /* JobStatus.Cancelled */)
                        AND j.job_kind_code = 20 /* JobKind.Permanent */;

                    /* The firing failure policy pauses only the failing firing's schedule on PerOccurrence (isolating other tenants)
                       and the slot's active schedules on Permanent. */
                    /* PerOccurrence joins on js.schedule_id = j.schedule_id, Permanent on js.job_id = j.job_id. Handler-failed slots
                       are not failed firings. */
                    INSERT INTO @policy_schedules (schedule_id, job_id)
                    SELECT js.schedule_id, j.job_id
                    FROM @done d
                    INNER JOIN @p_batch c ON c.job_id = d.job_id AND c.execution_number = d.execution_number
                    INNER JOIN {{schema}}.jobs j WITH (FORCESEEK) ON j.job_id = d.job_id
                    INNER JOIN {{schema}}.definitions jd WITH (FORCESEEK) ON jd.definition_id = j.definition_id
                    INNER JOIN {{schema}}.schedules js WITH (FORCESEEK (ix_schedules_job (job_id))) ON js.job_id = j.job_id AND js.job_id IS NOT NULL
                    WHERE
                        j.job_kind_code = 20 /* JobKind.Permanent */
                        AND d.job_status_code = 40 /* JobStatus.Idle */
                        AND c.succeeded = 0
                        AND jd.firing_failure_policy_code = 20 /* FiringFailurePolicy.Pause */
                        AND jd.definition_status_code = 10 /* DefinitionStatus.Active */;

                    INSERT INTO @policy_schedules (schedule_id, job_id)
                    SELECT js.schedule_id, f.job_id
                    FROM (
                        SELECT
                            j.job_id, j.schedule_id,
                            ROW_NUMBER() OVER (PARTITION BY j.schedule_id ORDER BY j.created_at_utc, j.job_id) AS rn
                        FROM @done d
                        INNER JOIN {{schema}}.jobs j WITH (FORCESEEK) ON j.job_id = d.job_id
                        INNER JOIN {{schema}}.definitions jd WITH (FORCESEEK) ON jd.definition_id = j.definition_id
                        WHERE
                            j.schedule_id IS NOT NULL
                            AND d.job_status_code = 200 /* JobStatus.Failed */
                            AND jd.firing_failure_policy_code = 20 /* FiringFailurePolicy.Pause */
                            AND jd.definition_status_code = 10 /* DefinitionStatus.Active */
                    ) f
                    INNER JOIN {{schema}}.schedules js WITH (FORCESEEK) ON js.schedule_id = f.schedule_id
                    WHERE f.rn = 1;

                    /* Lock every affected schedules_state row in id order before any write to one (docs/sql-internals.md, "Schedule
                       lock"). */
                    /* SQL Server locks them one id at a time. */
                    INSERT INTO @schedule_locks (schedule_id)
                    SELECT w.schedule_id FROM @wake_schedules w
                    UNION
                    SELECT x.schedule_id FROM @settled x WHERE x.schedule_id IS NOT NULL
                    UNION
                    SELECT p.schedule_id FROM @policy_schedules p;

                    IF EXISTS (SELECT 1 FROM @schedule_locks)
                        BEGIN
                            DECLARE @lock_schedule_id INT = (SELECT MIN(k.schedule_id) FROM @schedule_locks k);
                            DECLARE @schedule_state_lock INT;
                            WHILE @lock_schedule_id IS NOT NULL
                                BEGIN
                                    SELECT @schedule_state_lock = st.schedule_id
                                    FROM {{schema}}.schedules_state st WITH (UPDLOCK, ROWLOCK, FORCESEEK)
                                    WHERE st.schedule_id = @lock_schedule_id;
                                    SET @lock_schedule_id = (SELECT MIN(k.schedule_id) FROM @schedule_locks k WHERE k.schedule_id > @lock_schedule_id);
                                END;
                        END

                    IF EXISTS (SELECT 1 FROM @policy_schedules)
                        BEGIN
                            UPDATE js
                            SET
                                schedule_status_code = 30 /* ScheduleStatus.Paused */,
                                paused_until_utc = NULL,
                                pause_message = 'Paused by the firing failure policy: the last firing failed for good.',
                                modified_at_utc = @now,
                                version = js.version + 1
                            OUTPUT INSERTED.schedule_id, INSERTED.schedule_name, p.job_id INTO @policy_paused (schedule_id, schedule_name, job_id)
                            FROM @policy_schedules p
                            INNER JOIN {{schema}}.schedules js WITH (FORCESEEK) ON js.schedule_id = p.schedule_id
                            WHERE js.schedule_status_code = 10 /* ScheduleStatus.Active */
                            OPTION (FORCE ORDER, LOOP JOIN);

                        END

                    /* A permanent slot that landed Idle, Failed, or Cancelled settled its firing, so every member schedule parked on
                       the slot evaluates again; completion never moves a cursor. A charged root releases its schedule's capacity for
                       the envelope it settled above, and wakes the schedule when it waited for that capacity. */
                    /* One write per schedules_state row folds wakes, capacity release, and the policy's park (which wins over a
                       wake). */
                    UPDATE st
                    SET
                        outstanding_count = st.outstanding_count - k.released,
                        next_evaluation_at_utc = CASE
                            WHEN k.paused = 1 THEN NULL
                            WHEN
                                (k.slot_wake = 1 AND st.evaluation_status_code IN (20 /* ScheduleEvaluationStatus.WaitingForCapacity */, 50 /* ScheduleEvaluationStatus.JobUnavailable */))
                                OR (k.released > 0 AND st.evaluation_status_code = 20 /* ScheduleEvaluationStatus.WaitingForCapacity */)
                                THEN @now
                            ELSE st.next_evaluation_at_utc
                        END,
                        evaluation_status_code = CASE
                            WHEN
                                (k.slot_wake = 1 AND st.evaluation_status_code IN (20 /* ScheduleEvaluationStatus.WaitingForCapacity */, 50 /* ScheduleEvaluationStatus.JobUnavailable */))
                                OR (k.released > 0 AND st.evaluation_status_code = 20 /* ScheduleEvaluationStatus.WaitingForCapacity */)
                                THEN 10 /* ScheduleEvaluationStatus.Scheduled */
                            ELSE st.evaluation_status_code
                        END,
                        modified_at_utc = @now,
                        version = st.version + 1
                    FROM (
                        SELECT u.schedule_id, SUM(u.released) AS released, MAX(u.paused) AS paused, MAX(u.slot_wake) AS slot_wake
                        FROM (
                            SELECT w.schedule_id, 0 AS released, 0 AS paused, 1 AS slot_wake
                            FROM @wake_schedules w
                            UNION ALL
                            SELECT x.schedule_id, 1, 0, 0
                            FROM @settled x
                            WHERE x.schedule_id IS NOT NULL
                            UNION ALL
                            SELECT p.schedule_id, 0, 1, 0
                            FROM @policy_paused p
                        ) u
                        GROUP BY u.schedule_id
                    ) k
                    INNER JOIN {{schema}}.schedules_state st WITH (FORCESEEK) ON st.schedule_id = k.schedule_id
                    WHERE
                        k.released > 0
                        OR k.paused = 1
                        OR (k.slot_wake = 1 AND st.evaluation_status_code IN (20 /* ScheduleEvaluationStatus.WaitingForCapacity */, 50 /* ScheduleEvaluationStatus.JobUnavailable */))
                    OPTION (FORCE ORDER, LOOP JOIN);

                    IF EXISTS (SELECT 1 FROM @policy_paused)
                        INSERT INTO {{schema}}.events (
                            event_code, created_at_utc, namespace_id, entity_code, entity_id,
                            definition_id, tenant_id, lineage_root_job_id, execution_number, event_message, details_format_id, details)
                        SELECT
                            37 /* EventCode.SchedulePaused */, @now, j.namespace_id, 4 /* EntityKind.Job */, p.job_id,
                            j.definition_id, j.tenant_id, COALESCE(j.lineage_root_job_id, j.job_id), r.execution_number, 'Paused by the firing failure policy: the last firing failed for good.',
                            1 /* JobPayloadFormat.Json */, CONVERT(VARBINARY(MAX), '{"schedule":"' + p.schedule_name + '","reason":"firing-failed"}')
                        FROM @policy_paused p
                        INNER JOIN {{schema}}.jobs j WITH (FORCESEEK) ON j.job_id = p.job_id
                        INNER JOIN {{schema}}.jobs_state r WITH (FORCESEEK) ON r.job_id = p.job_id;
                END

            /* A laned job that finished, or that its handler paused, leaves the lane with no runner: the first unfinished
               member by position becomes Ready at its own due instant or now when it is Blocked, and any other head keeps
               the lane. */
            /* The lane lock taken above makes the read and the write one step. */
            IF @lanes = 1
                BEGIN
                    CREATE TABLE #promoted (lane_id BIGINT NOT NULL PRIMARY KEY);

                    UPDATE m
                    SET
                        job_status_code = 10 /* JobStatus.Ready */,
                        next_run_at_utc = CASE WHEN m.next_run_at_utc > @now THEN m.next_run_at_utc ELSE @now END,
                        modified_at_utc = @now,
                        version = m.version + 1
                    OUTPUT INSERTED.lane_id INTO #promoted (lane_id)
                    FROM (
                        SELECT DISTINCT d.lane_id
                        FROM @done d
                        WHERE
                            d.lane_id IS NOT NULL
                            AND d.job_status_code IN (
                                30 /* JobStatus.Paused */, 100 /* JobStatus.Succeeded */, 200 /* JobStatus.Failed */,
                                220 /* JobStatus.Cancelled */
                            )
                    ) settled
                    CROSS APPLY (
                        SELECT TOP (1) h.job_id, h.job_status_code
                        FROM {{schema}}.jobs_state h WITH (INDEX (ix_jobs_state_lane), FORCESEEK)
                        WHERE
                            h.lane_id = settled.lane_id
                            AND h.lane_id IS NOT NULL
                            AND h.job_status_code IN (
                                10 /* JobStatus.Ready */, 15 /* JobStatus.Blocked */, 20 /* JobStatus.Suspended */,
                                30 /* JobStatus.Paused */, 50 /* JobStatus.Executing */
                            )
                        ORDER BY h.lane_position
                    ) head
                    INNER JOIN {{schema}}.jobs_state m WITH (INDEX (pk_jobs_state), FORCESEEK, ROWLOCK) ON m.job_id = head.job_id
                    WHERE head.job_status_code = 15 /* JobStatus.Blocked */ AND m.job_status_code = 15 /* JobStatus.Blocked */;

                    UPDATE d
                    SET lane_promoted = 1
                    FROM @done d
                    INNER JOIN #promoted p ON p.lane_id = d.lane_id;
                END
            END

        /* A plain batch answers only the completions it did not land, which CompleteExecutionsHandler completes with the
           landed ones. */
        /* The answer is a statement of its own, so it reads a row the landing waited for as the other transaction
           committed it. */
        /* No result set when every one landed. */
        IF @p_plain = 0 OR @landed < (SELECT COUNT(*) FROM @p_batch)
            SELECT
                c.job_id,
                c.execution_number,
                CASE
                    WHEN d.job_id IS NOT NULL THEN 1 /* CompleteExecutionsAction.Completed */
                    WHEN
                        r.job_status_code IS NULL
                        OR r.job_status_code IN (
                            100 /* JobStatus.Succeeded */, 200 /* JobStatus.Failed */, 220 /* JobStatus.Cancelled */
                        )
                        THEN 3 /* CompleteExecutionsAction.AlreadyTerminal */
                    WHEN r.leased_by_worker_id IS NULL OR r.leased_by_worker_id <> @p_leased_by_worker_id
                        THEN 2 /* CompleteExecutionsAction.NotOwner */
                    ELSE 3 /* CompleteExecutionsAction.AlreadyTerminal */
                END AS action,
                r.job_status_code AS final_job_status_code,
                r.next_run_at_utc AS final_next_run_at_utc,
                @now AS db_now,
                CAST(COALESCE(d.parent_released, 0) AS TINYINT) AS parent_released,
                CAST(COALESCE(d.lane_promoted, 0) AS TINYINT) AS lane_promoted
            FROM @p_batch c
            LEFT JOIN @done d ON d.job_id = c.job_id AND d.execution_number = c.execution_number
            LEFT JOIN {{schema}}.jobs_state r WITH (FORCESEEK) ON r.job_id = c.job_id
            WHERE @p_plain = 0 OR d.job_id IS NULL;

        IF @entry_trancount = 0
            COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF @entry_trancount = 0 AND XACT_STATE() <> 0
            ROLLBACK TRANSACTION;
        THROW;
    END CATCH;
END;
