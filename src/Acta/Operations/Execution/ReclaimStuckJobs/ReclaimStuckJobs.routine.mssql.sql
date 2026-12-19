CREATE OR ALTER PROCEDURE {{schema}}.reclaim_stuck_jobs
    @p_namespace_id INT,
    @p_batch_size INT,
    @p_after_worker_id INT,
    @p_after_job_id BIGINT
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @entry_trancount INT = @@TRANCOUNT;
    BEGIN TRY
        IF @entry_trancount = 0
            BEGIN TRANSACTION;

        -- The namespace's schedule lock, shared, before any row lock (docs/sql-internals.md, "Schedule lock"): a reclaim
        -- settles firings as a completion does, so it waits out a registration, a retire, an override or a suspension.
        DECLARE @lock_result INT;
        DECLARE @lock_resource NVARCHAR(255) = N'{{schema}}.schedules.' + CAST(@p_namespace_id AS NVARCHAR(12));
        EXEC @lock_result = sys.sp_getapplock @lock_resource, 'Shared', 'Transaction', -1;
        IF @lock_result < 0
            THROW 51205, 'ACTA:SCHEDULE_LOCK:The namespace schedule lock was not granted (deadlock victim or cancelled).', 1;

        DECLARE @now DATETIME2(7) = SYSUTCDATETIME();

        DECLARE
            @reclaimed TABLE
            (
                job_id BIGINT NOT NULL PRIMARY KEY,
                namespace_id INT NOT NULL,
                execution_number BIGINT NOT NULL,
                lineage_root_job_id BIGINT NOT NULL,
                definition_id INT NOT NULL,
                tenant_id INT NULL,
                worker_id INT NOT NULL,
                to_status_code TINYINT NOT NULL,
                event_recording_code TINYINT NOT NULL,
                parent_job_id BIGINT NULL,
                job_ref UNIQUEIDENTIFIER NOT NULL,
                schedule_id INT NULL
            );

        /* A pass visits at most 1,000 of the namespace's lanes from a random id between its lowest and highest lane id,
           with wrap, seeks each head, and repairs at most 100 stranded ones in visiting order; a stranded lane's first
           unfinished member by position is Blocked. Every lane is visited eventually. */
        /* SQL Server seeks each head through ix_jobs_state_lane, named because a small jobs_state table tempts a scan
           (docs/sql-internals.md, "Lane lock order"). */
        DECLARE @window TABLE (ord INT IDENTITY (1, 1) PRIMARY KEY, lane_id BIGINT NOT NULL);
        DECLARE @stranded TABLE (lane_id BIGINT NOT NULL PRIMARY KEY);
        DECLARE @repaired TABLE (job_id BIGINT NOT NULL PRIMARY KEY);
        DECLARE @min_lane BIGINT, @max_lane BIGINT, @start_lane BIGINT, @window_count INT;
        -- The walk skips a lane or member another transaction holds: the repair re-reads each lane under its lock.
        SET @min_lane = (
            SELECT MIN(l.lane_id)
            FROM {{schema}}.lanes l WITH (READCOMMITTEDLOCK, READPAST)
            WHERE l.namespace_id = @p_namespace_id
        );
        SET @max_lane = (
            SELECT MAX(l.lane_id)
            FROM {{schema}}.lanes l WITH (READCOMMITTEDLOCK, READPAST)
            WHERE l.namespace_id = @p_namespace_id
        );
        IF @max_lane IS NOT NULL
            BEGIN
                SET @start_lane = @min_lane + CAST(FLOOR(RAND(CHECKSUM(NEWID())) * (@max_lane - @min_lane + 1)) AS BIGINT);
                INSERT INTO @window (lane_id)
                SELECT TOP (1000) l.lane_id
                FROM {{schema}}.lanes l WITH (READCOMMITTEDLOCK, READPAST)
                WHERE l.namespace_id = @p_namespace_id AND l.lane_id >= @start_lane
                ORDER BY l.lane_id;
                SET @window_count = @@ROWCOUNT;
                INSERT INTO @window (lane_id)
                SELECT TOP (1000 - @window_count) l.lane_id
                FROM {{schema}}.lanes l WITH (READCOMMITTEDLOCK, READPAST)
                WHERE l.namespace_id = @p_namespace_id AND l.lane_id < @start_lane
                ORDER BY l.lane_id;

                INSERT INTO @stranded (lane_id)
                SELECT TOP (100) w.lane_id
                FROM @window w
                CROSS APPLY (
                    SELECT TOP (1) m.job_status_code
                    FROM {{schema}}.jobs_state m WITH (INDEX (ix_jobs_state_lane), FORCESEEK, READCOMMITTEDLOCK, READPAST)
                    WHERE
                        m.lane_id = w.lane_id
                        AND m.lane_id IS NOT NULL
                        AND m.job_status_code IN (
                            10 /* JobStatus.Ready */, 15 /* JobStatus.Blocked */, 20 /* JobStatus.Suspended */,
                            30 /* JobStatus.Paused */, 50 /* JobStatus.Executing */
                        )
                    ORDER BY m.lane_position
                ) h
                WHERE
                    h.job_status_code = 15 /* JobStatus.Blocked */
                    AND NOT EXISTS (
                        SELECT 1
                        FROM {{schema}}.jobs_state o WITH (INDEX (ix_jobs_state_lane), FORCESEEK, READCOMMITTEDLOCK, READPAST)
                        WHERE
                            o.lane_id = w.lane_id
                            AND o.lane_id IS NOT NULL
                            AND o.job_status_code IN (
                                10 /* JobStatus.Ready */, 20 /* JobStatus.Suspended */,
                                50 /* JobStatus.Executing */
                            )
                    )
                ORDER BY w.ord;
            END;

        /* At most one batch of stuck rows a call, in the in-flight index's order after the cursor
           (ReclaimStuckJobsCommand.BatchSize). */
        /* They are read through the filtered ix_jobs_state_worker_inflight without holding locks, and only those rows
           are locked below, by primary key: the index is shared by every namespace, so holding its keys would make
           another namespace's sweep skip its own rows under READPAST. */
        DECLARE @stuck TABLE (job_id BIGINT NOT NULL PRIMARY KEY, lane_id BIGINT NULL, worker_id INT NOT NULL);
        INSERT INTO @stuck (job_id, lane_id, worker_id)
        SELECT TOP (@p_batch_size) r.job_id, r.lane_id, r.leased_by_worker_id
        FROM {{schema}}.jobs_state r WITH (READPAST, FORCESEEK (ix_jobs_state_worker_inflight (leased_by_worker_id)))
        WHERE
            r.job_status_code = 50 /* JobStatus.Executing */
            -- ix_jobs_state_worker_inflight's filter restated: a partial index serves only a query that states it.
            AND r.leased_by_worker_id IS NOT NULL
            AND r.lease_expires_at_utc < @now
            AND r.namespace_id = @p_namespace_id
            -- The first bound is what the seek starts from; the second passes the cursor's own worker's earlier jobs.
            AND r.leased_by_worker_id >= @p_after_worker_id
            AND (r.leased_by_worker_id > @p_after_worker_id OR r.job_id > @p_after_job_id)
        ORDER BY r.leased_by_worker_id, r.job_id;

        /* Lock order: the stuck rows' lanes and the stranded lanes in id order, then the jobs_state rows
           (docs/sql-internals.md, "Lane lock order"). A lane another transaction holds is skipped, and its stuck rows
           and repair wait for a later pass. */
        /* SQL Server locks them one UPDLOCK seek at a time. */
        DECLARE @candidates TABLE (lane_id BIGINT NOT NULL PRIMARY KEY);
        INSERT INTO @candidates (lane_id)
        SELECT k.lane_id
        FROM @stuck k
        WHERE k.lane_id IS NOT NULL
        UNION
        SELECT s.lane_id
        FROM @stranded s;

        DECLARE @lanes TABLE (lane_id BIGINT NOT NULL PRIMARY KEY);
        DECLARE @lane_cursor BIGINT = 0, @lane_next BIGINT, @lane_locked BIGINT;
        WHILE 1 = 1
            BEGIN
                SET @lane_next = NULL;
                SELECT TOP (1) @lane_next = c.lane_id
                FROM @candidates c
                WHERE c.lane_id > @lane_cursor
                ORDER BY c.lane_id;

                IF @lane_next IS NULL
                    BREAK;

                SET @lane_locked = NULL;
                SELECT @lane_locked = l.lane_id
                FROM {{schema}}.lanes l WITH (UPDLOCK, READPAST, ROWLOCK)
                WHERE l.lane_id = @lane_next;

                IF @lane_locked IS NOT NULL
                    INSERT INTO @lanes (lane_id) VALUES (@lane_locked);

                SET @lane_cursor = @lane_next;
            END;

        /* Each worker a stuck row names is stamped as its Orphaned event is written, so the purge keeps it while that
           event lasts. */
        /* The stamp is that event's instant. Workers lock before any jobs_state row, the order the heartbeat takes them. */
        UPDATE w
        SET
            modified_at_utc = @now,
            version = w.version + 1
        FROM {{schema}}.workers w WITH (FORCESEEK, ROWLOCK)
        INNER JOIN (
            SELECT DISTINCT k.worker_id
            FROM @stuck k
            WHERE
                k.lane_id IS NULL
                OR k.lane_id IN (SELECT e.lane_id FROM @lanes e)
        ) s ON s.worker_id = w.worker_id;

        -- The walk read without locks, so each stranded lane is re-read under its lock and repaired only when its first
        -- unfinished member by position is still Blocked and no member runs.
        UPDATE r
        SET
            job_status_code = 10 /* JobStatus.Ready */,
            next_run_at_utc = CASE WHEN r.next_run_at_utc > @now THEN r.next_run_at_utc ELSE @now END,
            modified_at_utc = @now,
            version = r.version + 1
        OUTPUT INSERTED.job_id INTO @repaired (job_id)
        FROM @stranded s
        INNER JOIN @lanes e ON e.lane_id = s.lane_id
        CROSS APPLY (
            SELECT TOP (1) m.job_id, m.job_status_code
            FROM {{schema}}.jobs_state m WITH (INDEX (ix_jobs_state_lane), FORCESEEK)
            WHERE
                m.lane_id = s.lane_id
                AND m.lane_id IS NOT NULL
                AND m.job_status_code IN (
                    10 /* JobStatus.Ready */, 15 /* JobStatus.Blocked */, 20 /* JobStatus.Suspended */,
                    30 /* JobStatus.Paused */, 50 /* JobStatus.Executing */
                )
            ORDER BY m.lane_position
        ) h
        INNER JOIN {{schema}}.jobs_state r WITH (FORCESEEK) ON r.job_id = h.job_id
        WHERE
            h.job_status_code = 15 /* JobStatus.Blocked */
            AND r.job_status_code = 15 /* JobStatus.Blocked */
            AND NOT EXISTS (
                SELECT 1
                FROM {{schema}}.jobs_state o WITH (INDEX (ix_jobs_state_lane), FORCESEEK)
                WHERE
                    o.lane_id = s.lane_id
                    AND o.lane_id IS NOT NULL
                    AND o.job_status_code IN (
                        10 /* JobStatus.Ready */, 20 /* JobStatus.Suspended */,
                        50 /* JobStatus.Executing */
                    )
            );

        INSERT INTO {{schema}}.events (
            event_code,
            created_at_utc,
            namespace_id,
            entity_code,
            entity_id,
            definition_id,
            tenant_id,
            lineage_root_job_id,
            execution_number,
            event_message,
            details_format_id,
            details
        )
        SELECT
            20 /* EventCode.JobResumed */,
            @now,
            j.namespace_id,
            4 /* EntityKind.Job */,
            j.job_id,
            j.definition_id,
            j.tenant_id,
            COALESCE(j.lineage_root_job_id, j.job_id),
            r.execution_number,
            N'Lane had no live head; crash recovery released its lowest Blocked member.',
            1 /* JobPayloadFormat.Json */,
            CAST('{"reason":"lane-repaired"}' AS VARBINARY(MAX))
        FROM @repaired x
        INNER JOIN {{schema}}.jobs j WITH (FORCESEEK) ON j.job_id = x.job_id
        INNER JOIN {{schema}}.jobs_state r WITH (FORCESEEK) ON r.job_id = x.job_id;

        WITH stuck AS (
            SELECT
                r.job_id,
                -- Saturates at 32767, the ceiling WorkerFinalizer.FailureCountCeiling names; registration caps MaxAttempts
                -- there.
                CASE WHEN r.failure_count >= 32767 THEN 32767 ELSE r.failure_count + 1 END AS new_failure_count,
                jd.max_attempts_effective AS max_attempts,
                jd.retention_seconds_effective AS retention_seconds,
                -- The job was parked on THIS checkpoint: the suspend copied its due into next_run_at_utc, so the equality names
                -- the wait this attempt woke for, and an unbounded wait (NULL due) matches nothing. Expired by this attempt: a
                -- later one replays past it and is charged.
                CASE WHEN EXISTS (
                    SELECT 1
                    FROM {{schema}}.checkpoints c WITH (FORCESEEK)
                    WHERE
                        c.job_id = r.job_id
                        AND c.checkpoint_kind_code IN (20 /* CheckpointKind.Signal */, 50 /* CheckpointKind.Child */)
                        AND c.checkpoint_status_code = 150 /* CheckpointStatus.Expired */
                        AND c.due_at_utc = r.next_run_at_utc
                        AND c.execution_number = r.execution_number
                ) THEN 1 ELSE 0 END AS wait_resolved,
                -- A slot's spent budget returns it to Idle with its firing settled Failed, never to Failed itself.
                CASE WHEN j.job_kind_code = 20 /* JobKind.Permanent */ THEN 1 ELSE 0 END AS is_slot
            FROM @stuck k
            INNER JOIN {{schema}}.jobs_state r WITH (READPAST, UPDLOCK, ROWLOCK, FORCESEEK) ON r.job_id = k.job_id
            INNER JOIN {{schema}}.jobs j WITH (FORCESEEK) ON j.job_id = r.job_id
            INNER JOIN {{schema}}.definitions jd WITH (FORCESEEK) ON jd.definition_id = j.definition_id
            WHERE
                r.job_status_code = 50 /* JobStatus.Executing */
                AND r.leased_by_worker_id IS NOT NULL
                AND r.lease_expires_at_utc < @now
                AND r.namespace_id = @p_namespace_id
                AND (r.lane_id IS NULL OR r.lane_id IN (SELECT e.lane_id FROM @lanes e))
        )

        -- Budget-neutral for a resolved wait: the surviving path would have ended this attempt at no cost, so the job
        -- goes back to Suspended on the same past deadline, unclaimed and uncharged, and the replay lands whatever
        -- outcome the waiting overload chooses.
        UPDATE r
        SET
            job_status_code = CASE
                WHEN s.wait_resolved = 1
                    THEN 20 /* JobStatus.Suspended */
                WHEN s.new_failure_count >= s.max_attempts
                    THEN CASE WHEN s.is_slot = 1 THEN 40 /* JobStatus.Idle */ ELSE 200 /* JobStatus.Failed */ END
                ELSE 10  /* JobStatus.Ready */
            END,
            failure_count = CASE
                WHEN s.wait_resolved = 1
                    THEN r.failure_count
                ELSE s.new_failure_count
            END,
            next_run_at_utc = CASE
                WHEN s.wait_resolved = 1
                    THEN r.next_run_at_utc
                WHEN s.new_failure_count >= s.max_attempts
                    THEN NULL
                ELSE @now
            END,
            leased_by_worker_id = NULL,
            lease_expires_at_utc = NULL,
            retention_until_utc = CASE
                WHEN s.wait_resolved = 0 AND s.is_slot = 0 AND s.new_failure_count >= s.max_attempts
                    THEN DATEADD(SECOND, s.retention_seconds, @now)
                ELSE r.retention_until_utc
            END,
            modified_at_utc = @now,
            version = r.version + 1
        OUTPUT
            INSERTED.job_id, j.namespace_id, INSERTED.execution_number,
            COALESCE(j.lineage_root_job_id, j.job_id), j.definition_id, j.tenant_id, DELETED.leased_by_worker_id,
            INSERTED.job_status_code, j.event_recording_code,
            j.parent_job_id, j.job_ref, j.schedule_id
        INTO
            @reclaimed (
                job_id, namespace_id, execution_number, lineage_root_job_id,
                definition_id, tenant_id, worker_id, to_status_code, event_recording_code, parent_job_id,
                job_ref, schedule_id
            )
        -- FORCESEEK keeps this update on a key seek instead of a lock-escalating scan of jobs_state; see
        -- docs/sql-internals.md.
        FROM {{schema}}.jobs_state r WITH (FORCESEEK)
        INNER JOIN stuck s ON s.job_id = r.job_id
        INNER JOIN {{schema}}.jobs j WITH (FORCESEEK) ON j.job_id = r.job_id;

        -- An orphaned attempt that spent the budget is the job failing for good; any other lands Ready or back on its
        -- wait. Every recording level records it in this transaction, so the projector meets every lease-loss transition
        -- it alerts on.
        INSERT INTO {{schema}}.events (
            event_code,
            created_at_utc,
            namespace_id,
            entity_code,
            entity_id,
            definition_id,
            tenant_id,
            lineage_root_job_id,
            worker_id,
            execution_number,
            event_message,
            details_format_id,
            details
        )
        SELECT
            CASE WHEN to_status_code = 200 /* JobStatus.Failed */ THEN 13 /* EventCode.JobFailed */ ELSE 10 /* EventCode.JobExecutionOrphaned */ END,
            @now,
            namespace_id,
            4 /* EntityKind.Job */,
            job_id,
            definition_id,
            tenant_id,
            lineage_root_job_id,
            worker_id,
            execution_number,
            -- Suspended is reachable only through the resolved-wait arm above, so the landed status is what tells the two
            -- messages apart.
            CASE WHEN to_status_code = 20 /* JobStatus.Suspended */
                THEN N'Worker lease expired while an expired wait was resolving; re-armed on the same deadline with no attempt charged.'
                ELSE N'Worker lease expired; reclaimed by crash recovery.'
            END,
            1 /* JobPayloadFormat.Json */,
            CAST(
                CASE to_status_code
                    WHEN 200 /* JobStatus.Failed */ THEN '{"reason":"lease-expired"}'
                    WHEN 40 /* JobStatus.Idle */ THEN '{"reason":"lease-expired","to":"idle"}'
                    WHEN 20 /* JobStatus.Suspended */ THEN '{"reason":"lease-expired","to":"suspended"}'
                    ELSE '{"reason":"lease-expired","to":"ready"}'
                END AS VARBINARY(MAX)
            )
        FROM @reclaimed;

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

        -- A lost attempt that spent the budget settles the firing Failed: a slot's, which wakes the members parked on
        -- the slot, or a charged root's, which releases its schedule's capacity.
        UPDATE cp
        SET
            checkpoint_status_code = 200 /* CheckpointStatus.Failed */,
            execution_number = NULL,
            modified_at_utc = @now,
            version = cp.version + 1
        OUTPUT INSERTED.job_id, r.schedule_id INTO @settled (job_id, schedule_id)
        FROM {{schema}}.checkpoints cp WITH (FORCESEEK)
        INNER JOIN @reclaimed r ON r.job_id = cp.job_id
        WHERE
            cp.checkpoint_kind_code = 60 /* CheckpointKind.Firing */
            AND cp.checkpoint_name = 'sys.firing'
            AND cp.checkpoint_status_code = 10 /* CheckpointStatus.Pending */
            AND (r.to_status_code = 40 /* JobStatus.Idle */ OR (r.to_status_code = 200 /* JobStatus.Failed */ AND r.schedule_id IS NOT NULL));

        INSERT INTO @wake_schedules (schedule_id)
        SELECT DISTINCT js.schedule_id
        FROM @reclaimed r
        INNER JOIN {{schema}}.schedules js WITH (FORCESEEK (ix_schedules_job (job_id))) ON js.job_id = r.job_id AND js.job_id IS NOT NULL
        WHERE r.to_status_code = 40 /* JobStatus.Idle */;

        -- A lost attempt that spent the budget is a firing that failed for good: the definition's firing failure policy
        -- applies as it does on a completion, pausing only the owning schedule for a per-occurrence root and the slot's
        -- schedules for a permanent slot.
        INSERT INTO @policy_schedules (schedule_id, job_id)
        SELECT js.schedule_id, r.job_id
        FROM @reclaimed r
        INNER JOIN {{schema}}.definitions jd WITH (FORCESEEK) ON jd.definition_id = r.definition_id
        INNER JOIN {{schema}}.schedules js WITH (FORCESEEK (ix_schedules_job (job_id))) ON js.job_id = r.job_id AND js.job_id IS NOT NULL
        WHERE
            r.to_status_code = 40 /* JobStatus.Idle */
            AND jd.firing_failure_policy_code = 20 /* FiringFailurePolicy.Pause */
            AND jd.definition_status_code = 10 /* DefinitionStatus.Active */;

        INSERT INTO @policy_schedules (schedule_id, job_id)
        SELECT js.schedule_id, f.job_id
        FROM (
            SELECT
                r.job_id, r.schedule_id,
                ROW_NUMBER() OVER (PARTITION BY r.schedule_id ORDER BY j.created_at_utc, r.job_id) AS rn
            FROM @reclaimed r
            INNER JOIN {{schema}}.jobs j WITH (FORCESEEK) ON j.job_id = r.job_id
            INNER JOIN {{schema}}.definitions jd WITH (FORCESEEK) ON jd.definition_id = r.definition_id
            WHERE
                r.to_status_code = 200 /* JobStatus.Failed */
                AND r.schedule_id IS NOT NULL
                AND jd.firing_failure_policy_code = 20 /* FiringFailurePolicy.Pause */
                AND jd.definition_status_code = 10 /* DefinitionStatus.Active */
        ) f
        INNER JOIN {{schema}}.schedules js WITH (FORCESEEK) ON js.schedule_id = f.schedule_id
        WHERE f.rn = 1;

        -- Lock every affected schedules_state row in id order before any write to one (docs/sql-internals.md, "Schedule
        -- lock").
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
                37 /* EventCode.SchedulePaused */, @now, r.namespace_id, 4 /* EntityKind.Job */, r.job_id,
                r.definition_id, r.tenant_id, r.lineage_root_job_id, r.execution_number, 'Paused by the firing failure policy: the last firing failed for good.',
                1 /* JobPayloadFormat.Json */, CONVERT(VARBINARY(MAX), '{"schedule":"' + p.schedule_name + '","reason":"firing-failed"}')
            FROM @policy_paused p
            INNER JOIN @reclaimed r ON r.job_id = p.job_id;

        /* A head reclaimed to Failed hands its lane to the first unfinished member by position when that member is
           Blocked and no member runs; a head re-armed Ready keeps its lane. */
        /* Promotion runs under the lane locks and re-reads each head rather than trusting the walk. */
        UPDATE r
        SET
            job_status_code = 10 /* JobStatus.Ready */,
            next_run_at_utc = CASE WHEN r.next_run_at_utc > @now THEN r.next_run_at_utc ELSE @now END,
            modified_at_utc = @now,
            version = r.version + 1
        FROM @lanes e
        CROSS APPLY (
            SELECT TOP (1) m.job_id, m.job_status_code
            FROM {{schema}}.jobs_state m WITH (INDEX (ix_jobs_state_lane), FORCESEEK)
            WHERE
                m.lane_id = e.lane_id
                AND m.lane_id IS NOT NULL
                AND m.job_status_code IN (
                    10 /* JobStatus.Ready */, 15 /* JobStatus.Blocked */, 20 /* JobStatus.Suspended */,
                    30 /* JobStatus.Paused */, 50 /* JobStatus.Executing */
                )
            ORDER BY m.lane_position
        ) h
        INNER JOIN {{schema}}.jobs_state r WITH (FORCESEEK) ON r.job_id = h.job_id
        WHERE
            h.job_status_code = 15 /* JobStatus.Blocked */
            AND r.job_status_code = 15 /* JobStatus.Blocked */
            AND NOT EXISTS (
                SELECT 1
                FROM {{schema}}.jobs_state o WITH (INDEX (ix_jobs_state_lane), FORCESEEK)
                WHERE
                    o.lane_id = e.lane_id
                    AND o.lane_id IS NOT NULL
                    AND o.job_status_code IN (
                        10 /* JobStatus.Ready */, 20 /* JobStatus.Suspended */,
                        50 /* JobStatus.Executing */
                    )
            );

        SELECT
            job_id,
            to_status_code AS to_status,
            parent_job_id,
            job_ref,
            CAST(0 AS TINYINT) AS lane_repaired,
            NULL AS after_worker_id
        FROM @reclaimed
        UNION ALL
        SELECT
            job_id,
            CAST(10 /* JobStatus.Ready */ AS TINYINT) AS to_status,
            NULL AS parent_job_id,
            NULL AS job_ref,
            CAST(1 AS TINYINT) AS lane_repaired,
            NULL AS after_worker_id
        FROM @repaired
        UNION ALL
        -- A full batch answers the last row it read, its job and its worker, so the next call reads on past it.
        SELECT
            b.job_id,
            NULL AS to_status,
            NULL AS parent_job_id,
            NULL AS job_ref,
            CAST(0 AS TINYINT) AS lane_repaired,
            b.worker_id AS after_worker_id
        FROM (SELECT TOP (1) k.job_id, k.worker_id FROM @stuck k ORDER BY k.worker_id DESC, k.job_id DESC) b
        WHERE (SELECT COUNT(*) FROM @stuck) = @p_batch_size;

        IF @entry_trancount = 0
            COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF @entry_trancount = 0 AND XACT_STATE() <> 0
            ROLLBACK TRANSACTION;
        THROW;
    END CATCH;
END;
