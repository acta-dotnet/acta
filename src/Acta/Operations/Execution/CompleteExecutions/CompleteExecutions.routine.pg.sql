CREATE OR REPLACE FUNCTION {{schema}}.complete_executions(
    p_leased_by_worker_id INT4,
    p_job_ids BIGINT[],
    p_execution_numbers BIGINT[],
    p_succeeded BOOLEAN[],
    p_result_format_ids SMALLINT[],
    p_results BYTEA[],
    p_event_codes SMALLINT[],
    p_reasons VARCHAR[],
    p_reason_facts VARCHAR[],
    p_event_messages VARCHAR[],
    p_duration_ms INT4[],
    p_wait_ms INT4[],
    p_failure_counts INT4[],
    p_retention_seconds INT4[],
    p_reschedule_event_codes SMALLINT[],
    p_reschedule_delay_seconds INT4[],
    p_reschedule_resume_at_utc TIMESTAMPTZ[],
    p_wait_signal_names VARCHAR[],
    p_handler_job_status_codes SMALLINT[],
    p_final_job_status_codes SMALLINT[],
    p_job_next_run_at_utc TIMESTAMPTZ[],
    p_has_schedule BOOLEAN[],
    p_definition_ids INT4[],
    p_tenant_ids INT4[],
    p_event_recording_codes SMALLINT[],
    p_alerts_enabled BOOLEAN[],
    p_plain BOOLEAN,
    p_schedule_lock_key INT4
)
RETURNS TABLE (
    job_id BIGINT,
    execution_number BIGINT,
    action SMALLINT,
    final_job_status_code SMALLINT,
    final_next_run_at_utc TIMESTAMPTZ,
    db_now TIMESTAMPTZ,
    parent_released SMALLINT,
    lane_promoted SMALLINT
)
LANGUAGE plpgsql
AS $$
DECLARE
    v_locked_count BIGINT;
    v_done BIGINT[];
    v_children BIGINT[];
    v_parents BIGINT[];
    v_parent_locks BIGINT[];
    v_laned BIGINT[];
    v_released BIGINT[];
    v_promoted BIGINT[];
    v_recovered BIGINT[];
    v_wake_slots BIGINT[] := '{}';
    v_settled_schedules INT4[] := '{}';
    v_pause_jobs BIGINT[] := '{}';
    v_locked_schedules INT4[];
    v_missed_job_ids BIGINT[];
    v_missed_execution_numbers BIGINT[];
BEGIN
    /* A plain batch (the binder marks one with no shape, lane, or parent) takes a short path. */
    /* PostgreSQL lands, stores and audits it in one statement, so it pays for one plan and one executor start
       rather than one per step. */
    /* A plain landing's event takes the job's definition, tenant and recording from the claim, so it reads no jobs
       row; a plain job is a root, its own lineage root. */
    IF p_plain THEN
        WITH completions AS (
            SELECT *
            FROM unnest(
                p_job_ids, p_execution_numbers, p_succeeded, p_result_format_ids, p_results,
                p_event_codes, p_reasons, p_reason_facts, p_event_messages, p_duration_ms, p_wait_ms, p_failure_counts, p_retention_seconds,
                p_definition_ids, p_tenant_ids, p_event_recording_codes, p_alerts_enabled
            ) AS c (
                job_id, execution_number, succeeded, result_format_id, result,
                event_code, reason, reason_facts, event_message, duration_ms, wait_ms, failure_count, retention_seconds,
                definition_id, tenant_id, event_recording_code, alerts_enabled
            )
        ),
        eligible AS (
            SELECT r.job_id, r.execution_number, r.failure_count AS prior_failure_count
            -- One pk_jobs_state probe per completion, in the job id order the finalizer sends (docs/sql-internals.md, "Locks
            -- on several rows").
            FROM completions c
            CROSS JOIN LATERAL (
                SELECT r.job_id, r.execution_number, r.failure_count
                FROM {{schema}}.jobs_state r
                WHERE
                    r.job_id = c.job_id
                    AND r.execution_number = c.execution_number
                    AND r.job_status_code = 50 /* JobStatus.Executing */
                    AND r.leased_by_worker_id IS NOT DISTINCT FROM p_leased_by_worker_id
                FOR UPDATE OF r
            ) r
        ),
        done AS (
            UPDATE {{schema}}.jobs_state r
            SET
                job_status_code = CASE WHEN c.succeeded THEN 100 /* JobStatus.Succeeded */ ELSE 200 /* JobStatus.Failed */ END,
                next_run_at_utc = NULL,
                failure_count = COALESCE(c.failure_count, r.failure_count),
                leased_by_worker_id = NULL,
                lease_expires_at_utc = NULL,
                retention_until_utc = COALESCE(now() + c.retention_seconds * INTERVAL '1 second', r.retention_until_utc),
                result_format_id = c.result_format_id,
                result = c.result,
                modified_at_utc = now(),
                version = r.version + 1
            FROM eligible e
            INNER JOIN completions c ON c.job_id = e.job_id AND c.execution_number = e.execution_number
            WHERE r.job_id = e.job_id
            RETURNING
                r.job_id, r.execution_number, r.namespace_id, e.prior_failure_count,
                c.event_code, c.reason, c.reason_facts, c.event_message, c.duration_ms, c.wait_ms,
                c.definition_id, c.tenant_id, c.event_recording_code, c.alerts_enabled
        ),
        -- The attempt's own event under the recording gates and the alert overlay, as in the full path below; a plain
        -- landing is never a recurring fire, so the overlay's success test is the attempt number alone.
        -- PostgreSQL appends a namespace's events from many sessions at once and takes no event append lock.
        finished AS (
            INSERT INTO {{schema}}.events (
                event_code, created_at_utc, namespace_id,
                entity_code, entity_id,
                definition_id, tenant_id, lineage_root_job_id,
                worker_id, execution_number, duration_ms, wait_ms,
                event_message, details_format_id, details
            )
            SELECT
                d.event_code, now(), d.namespace_id,
                4 /* EntityKind.Job */, d.job_id,
                d.definition_id, d.tenant_id, d.job_id,
                p_leased_by_worker_id, d.execution_number, d.duration_ms, d.wait_ms,
                d.event_message,
                CASE WHEN d.reason IS NULL THEN 0 /* JobPayloadFormat.None */ ELSE 1 /* JobPayloadFormat.Json */ END,
                convert_to('{"reason":"' || d.reason || '"' || COALESCE(d.reason_facts, '') || '}', 'UTF8')
            FROM done d
            WHERE
                d.event_recording_code = 20 /* EventRecording.Audit */
                OR (
                    d.event_recording_code = 10 /* EventRecording.Failures */
                    AND (d.event_code = 13 /* EventCode.JobFailed */ OR (d.event_code = 11 /* EventCode.JobExecutionSucceeded */ AND d.prior_failure_count > 0))
                )
                OR (d.event_code = 11 /* EventCode.JobExecutionSucceeded */ AND d.execution_number > 1 AND d.alerts_enabled)
            RETURNING 1
        )
        SELECT array_agg(c.job_id), array_agg(c.execution_number)
        INTO v_missed_job_ids, v_missed_execution_numbers
        FROM completions c
        LEFT JOIN done d ON d.job_id = c.job_id AND d.execution_number = c.execution_number
        WHERE d.job_id IS NULL;

        /* A plain batch answers only the completions it did not land, which CompleteExecutionsHandler completes with the
           landed ones. */
        /* The answer is a statement of its own, so it reads a row the landing waited for as the other transaction
           committed it. */
        /* PostgreSQL would read such a row in the landing's own statement as it stood before that commit. It runs the
           answer only when a completion did not land. */
        IF v_missed_job_ids IS NOT NULL THEN
            RETURN QUERY
            SELECT
                c.job_id,
                c.execution_number,
                CAST(CASE
                    WHEN
                        r.job_status_code IS NULL
                        OR r.job_status_code IN (100 /* JobStatus.Succeeded */, 200 /* JobStatus.Failed */, 220 /* JobStatus.Cancelled */)
                        THEN 3 /* CompleteExecutionsAction.AlreadyTerminal */
                    WHEN r.leased_by_worker_id IS DISTINCT FROM p_leased_by_worker_id THEN 2 /* CompleteExecutionsAction.NotOwner */
                    ELSE 3 /* CompleteExecutionsAction.AlreadyTerminal */
                END AS SMALLINT),
                r.job_status_code,
                r.next_run_at_utc,
                now(),
                CAST(0 AS SMALLINT),
                CAST(0 AS SMALLINT)
            FROM unnest(v_missed_job_ids, v_missed_execution_numbers) AS c (job_id, execution_number)
            -- OFFSET 0 keeps the planner from turning the probe of each row into a join.
            LEFT JOIN LATERAL (
                SELECT r.job_status_code, r.leased_by_worker_id, r.next_run_at_utc
                FROM {{schema}}.jobs_state r
                WHERE r.job_id = c.job_id
                OFFSET 0
            ) r ON true;
        END IF;
        RETURN;
    END IF;

    -- Each fired slot's or charged root's namespace schedule lock, shared, before any other lock
    -- (docs/sql-internals.md, "Schedule lock").
    IF cardinality(array_remove(p_final_job_status_codes, NULL)) > 0 OR true = ANY (p_has_schedule) THEN
        SELECT count(locked_rows.locked) INTO v_locked_count
        FROM (
            SELECT pg_advisory_xact_lock_shared(p_schedule_lock_key, n.namespace_id) AS locked
            FROM (
                SELECT DISTINCT r.namespace_id
                FROM unnest(p_job_ids, p_final_job_status_codes, p_has_schedule) AS c (job_id, final_job_status_code, has_schedule)
                CROSS JOIN LATERAL (
                    SELECT r.namespace_id
                    FROM {{schema}}.jobs_state r
                    WHERE r.job_id = c.job_id
                    OFFSET 0
                ) r
                WHERE c.final_job_status_code IS NOT NULL OR c.has_schedule
                ORDER BY r.namespace_id
            ) n
        ) locked_rows;
    END IF;

    /* Every completion takes the same steps, each skipped when no row needs it. */
    /* Locks are then taken lanes first, then own and parent jobs_state rows in one pass, the checkpoints own rows
       await, parent latches, and then schedules_state and schedules, each but the latches in key order
       (docs/sql-internals.md, "Lane lock order"). lane_id and parent_job_id never change. */
    /* Each read of jobs, jobs_state and checkpoints below is a key probe ("Locking reads seek"). CockroachDB keeps
       one routine snapshot unless the holder writes the row it locked; PostgreSQL and YugabyteDB read each statement
       afresh, so a plain FOR UPDATE holds the lane without leaving a dead tuple. */
    IF current_setting('crdb_version', true) IS NOT NULL THEN
        WITH locked_rows AS (
            SELECT l.lane_id
            FROM unnest(ARRAY(
                SELECT DISTINCT r.lane_id
                FROM {{schema}}.jobs_state r
                WHERE r.job_id = ANY (p_job_ids) AND r.lane_id IS NOT NULL
                ORDER BY r.lane_id
            )) AS k (lane_id)
            CROSS JOIN LATERAL (
                SELECT l.lane_id
                FROM {{schema}}.lanes l
                WHERE l.lane_id = k.lane_id
                FOR UPDATE OF l
            ) l
        )
        UPDATE {{schema}}.lanes l
        SET last_position = l.last_position
        FROM locked_rows k
        WHERE l.lane_id = k.lane_id;
    ELSE
        SELECT count(*) INTO v_locked_count
        FROM unnest(ARRAY(
            SELECT DISTINCT r.lane_id
            FROM unnest(p_job_ids) AS c (job_id)
            CROSS JOIN LATERAL (
                SELECT r.lane_id
                FROM {{schema}}.jobs_state r
                WHERE r.job_id = c.job_id AND r.lane_id IS NOT NULL
                OFFSET 0
            ) r
            ORDER BY r.lane_id
        )) AS k (lane_id)
        CROSS JOIN LATERAL (
            SELECT 1
            FROM {{schema}}.lanes l
            WHERE l.lane_id = k.lane_id
            FOR UPDATE OF l
        ) locked_rows;
    END IF;

    -- One read without a lock gives each row's parent.
    SELECT
        array_agg(j.parent_job_id ORDER BY c.ord),
        array_agg(j.parent_job_id) FILTER (
            WHERE j.parent_job_id IS NOT NULL AND c.wait_signal_name IS NULL AND c.reschedule_event_code IS NULL
        )
    INTO v_parents, v_parent_locks
    FROM unnest(p_job_ids, p_wait_signal_names, p_reschedule_event_codes) WITH ORDINALITY AS c (
        job_id, wait_signal_name, reschedule_event_code, ord
    )
    LEFT JOIN LATERAL (
        SELECT j.parent_job_id
        FROM {{schema}}.jobs j
        WHERE j.job_id = c.job_id
        OFFSET 0
    ) j ON true;

    -- A batch with a child that can land takes its rows and those parents in one job id order: in two ordered
    -- passes, two batches that each hold a row the other needs as a parent deadlock. A row that waits or re-arms
    -- cannot land terminal, so its parent stays out of the locks.
    IF v_parent_locks IS NOT NULL THEN
        SELECT count(*) INTO v_locked_count
        FROM unnest(ARRAY(
            SELECT DISTINCT x.job_id
            FROM unnest(p_job_ids || v_parent_locks) AS x (job_id)
            ORDER BY x.job_id
        )) AS k (job_id)
        CROSS JOIN LATERAL (
            SELECT 1
            FROM {{schema}}.jobs_state r
            WHERE r.job_id = k.job_id
            FOR UPDATE OF r
        ) locked_rows;
    END IF;

    WITH completions AS (
        SELECT *
        FROM unnest(
            p_job_ids, p_execution_numbers, p_succeeded, p_result_format_ids, p_results, p_failure_counts, p_retention_seconds,
            p_reschedule_event_codes, p_reschedule_delay_seconds, p_reschedule_resume_at_utc, p_wait_signal_names,
            p_handler_job_status_codes, p_final_job_status_codes, p_job_next_run_at_utc, v_parents
        ) AS c (
            job_id, execution_number, succeeded, result_format_id, result, failure_count, retention_seconds,
            reschedule_event_code, reschedule_delay_seconds, reschedule_resume_at_utc, wait_signal_name,
            handler_job_status_code, final_job_status_code, job_next_run_at_utc, parent_job_id
        )
    ),
    /* Each completion's jobs_state row is locked by its key, in job id order. */
    /* One pk_jobs_state probe per completion, as in the plain path. */
    eligible AS (
        SELECT
            r.job_id,
            r.execution_number,
            r.failure_count AS prior_failure_count,
            r.lane_id,
            c.parent_job_id,
            -- A wait with no checkpoint has nothing to wait on, so it lands Ready as one whose raise won the race does.
            COALESCE(s.checkpoint_status_code, 110 /* CheckpointStatus.Set */) AS sig_state,
            s.due_at_utc AS sig_due
        FROM completions c
        CROSS JOIN LATERAL (
            SELECT r.job_id, r.execution_number, r.failure_count, r.lane_id
            FROM {{schema}}.jobs_state r
            WHERE
                r.job_id = c.job_id
                AND r.execution_number = c.execution_number
                AND r.job_status_code = 50 /* JobStatus.Executing */
                AND r.leased_by_worker_id IS NOT DISTINCT FROM p_leased_by_worker_id
            FOR UPDATE OF r
        ) r
        /* The awaited checkpoint is the only place a wait's deadline lives, and a raise that won the race lands the job
           Ready. */
        /* PostgreSQL locks its row, which is what settles that race. */
        LEFT JOIN LATERAL (
            SELECT s.checkpoint_status_code, s.due_at_utc
            FROM {{schema}}.checkpoints s
            WHERE
                c.wait_signal_name IS NOT NULL
                AND s.job_id = r.job_id
                AND s.checkpoint_kind_code IN (20 /* CheckpointKind.Signal */, 50 /* CheckpointKind.Child */)
                AND s.checkpoint_name = c.wait_signal_name
            FOR UPDATE OF s
        ) s ON true
    ),
    done AS (
        UPDATE {{schema}}.jobs_state r
        SET
            job_status_code = t.to_status,
            next_run_at_utc = CASE
                WHEN t.to_status IN (100 /* JobStatus.Succeeded */, 200 /* JobStatus.Failed */, 220 /* JobStatus.Cancelled */) THEN NULL
                WHEN c.wait_signal_name IS NOT NULL AND e.sig_state = 110 /* CheckpointStatus.Set */ THEN now()
                WHEN c.wait_signal_name IS NOT NULL THEN e.sig_due
                WHEN c.reschedule_event_code IS NOT NULL
                    THEN COALESCE(c.reschedule_resume_at_utc, now() + c.reschedule_delay_seconds * INTERVAL '1 second')
                -- A handler's pause keeps a next run, which marks it held with its firing outstanding.
                WHEN c.handler_job_status_code = 30 /* JobStatus.Paused */ THEN now()
                ELSE c.job_next_run_at_utc
            END,
            failure_count = COALESCE(c.failure_count, r.failure_count),
            leased_by_worker_id = NULL,
            lease_expires_at_utc = NULL,
            retention_until_utc = CASE
                WHEN
                    t.to_status IN (100 /* JobStatus.Succeeded */, 200 /* JobStatus.Failed */, 220 /* JobStatus.Cancelled */)
                    AND c.retention_seconds IS NOT NULL
                    THEN now() + c.retention_seconds * INTERVAL '1 second'
                ELSE r.retention_until_utc
            END,
            result_format_id = c.result_format_id,
            result = c.result,
            modified_at_utc = now(),
            version = r.version + 1
        FROM eligible e
        INNER JOIN completions c ON c.job_id = e.job_id AND c.execution_number = e.execution_number
        CROSS JOIN LATERAL (
            SELECT CASE
                WHEN c.wait_signal_name IS NOT NULL AND e.sig_state = 110 /* CheckpointStatus.Set */ THEN 10 /* JobStatus.Ready */
                WHEN c.wait_signal_name IS NOT NULL THEN 20 /* JobStatus.Suspended */
                WHEN c.reschedule_event_code IS NOT NULL THEN 10 /* JobStatus.Ready */
                WHEN c.handler_job_status_code IS NOT NULL THEN c.handler_job_status_code
                WHEN c.final_job_status_code IS NOT NULL THEN c.final_job_status_code
                WHEN c.succeeded THEN 100 /* JobStatus.Succeeded */
                ELSE 200 /* JobStatus.Failed */
            END AS to_status
        ) t
        WHERE r.job_id = e.job_id
        RETURNING r.job_id, r.execution_number, r.job_status_code, e.lane_id, e.parent_job_id, e.prior_failure_count
    )
    SELECT
        array_agg(d.job_id),
        -- Only a child that landed terminal touches its parent, whose row the batch holds.
        array_agg(d.job_id) FILTER (
            WHERE
                d.parent_job_id IS NOT NULL
                AND d.job_status_code IN (100 /* JobStatus.Succeeded */, 200 /* JobStatus.Failed */, 220 /* JobStatus.Cancelled */)
        ),
        array_agg(d.job_id) FILTER (WHERE d.lane_id IS NOT NULL),
        -- A success is a recovery when the job had counted failures before this landing reset them.
        array_agg(d.job_id) FILTER (WHERE d.prior_failure_count > 0)
    INTO v_done, v_children, v_laned, v_recovered
    FROM done d;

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
        c.event_code, now(), j.namespace_id,
        4 /* EntityKind.Job */, r.job_id,
        j.definition_id, j.tenant_id, COALESCE(j.lineage_root_job_id, j.job_id),
        p_leased_by_worker_id, r.execution_number, c.duration_ms, c.wait_ms,
        -- A yield carries no sentence: the job's event below says what the job did.
        CASE WHEN c.event_code <> 12 /* EventCode.JobExecutionYielded */ THEN c.event_message END,
        CASE WHEN x.details IS NULL THEN 0 /* JobPayloadFormat.None */ ELSE 1 /* JobPayloadFormat.Json */ END,
        convert_to(x.details, 'UTF8')
    FROM unnest(
        p_job_ids, p_execution_numbers, p_event_codes, p_reasons, p_reason_facts, p_event_messages, p_duration_ms, p_wait_ms,
        p_reschedule_event_codes, p_handler_job_status_codes, p_final_job_status_codes, p_alerts_enabled
    ) AS c (
        job_id, execution_number, event_code, reason, reason_facts, event_message, duration_ms, wait_ms,
        reschedule_event_code, handler_job_status_code, final_job_status_code, alerts_enabled
    )
    CROSS JOIN LATERAL (
        SELECT r.job_id, r.execution_number, r.job_status_code
        FROM {{schema}}.jobs_state r
        WHERE r.job_id = c.job_id AND r.execution_number = c.execution_number
        OFFSET 0
    ) r
    CROSS JOIN LATERAL (
        SELECT j.job_id, j.namespace_id, j.definition_id, j.tenant_id, j.lineage_root_job_id, j.event_recording_code
        FROM {{schema}}.jobs j
        WHERE j.job_id = c.job_id
        OFFSET 0
    ) j
    CROSS JOIN LATERAL (
        SELECT CASE
            WHEN c.event_code = 9 /* EventCode.JobExecutionFailed */
                THEN ',"to":"' || CASE r.job_status_code
                    WHEN 10 /* JobStatus.Ready */ THEN 'ready'
                    WHEN 20 /* JobStatus.Suspended */ THEN 'suspended'
                    WHEN 30 /* JobStatus.Paused */ THEN 'paused'
                    WHEN 40 /* JobStatus.Idle */ THEN 'idle'
                END || '"'
            WHEN c.event_code = 12 /* EventCode.JobExecutionYielded */
                THEN ',"outcome":"' || CASE
                    WHEN c.reschedule_event_code = 25 /* EventCode.JobSuspended */ THEN 'suspended'
                    WHEN c.reschedule_event_code = 23 /* EventCode.JobSlept */ THEN 'slept'
                    WHEN c.reschedule_event_code IS NOT NULL THEN 'rescheduled'
                    WHEN c.handler_job_status_code = 30 /* JobStatus.Paused */ THEN 'paused'
                    ELSE 'cancelled'
                END || '"'
        END AS head
    ) h
    CROSS JOIN LATERAL (
        SELECT NULLIF('{' || substr(concat(h.head, ',"reason":"' || c.reason || '"', c.reason_facts), 2) || '}', '{}') AS details
    ) x
    WHERE
        c.job_id = ANY (v_done)
        AND (
            j.event_recording_code = 20 /* EventRecording.Audit */
            OR (
                j.event_recording_code = 10 /* EventRecording.Failures */
                AND (
                    c.event_code IN (9 /* EventCode.JobExecutionFailed */, 13 /* EventCode.JobFailed */)
                    OR (c.event_code = 11 /* EventCode.JobExecutionSucceeded */ AND c.job_id = ANY (v_recovered))
                )
            )
            OR (
                c.event_code = 11 /* EventCode.JobExecutionSucceeded */
                AND c.execution_number > 1
                AND c.final_job_status_code IS NULL
                AND c.alerts_enabled
            )
        );

    -- At Audit each shape also says what it did: held or cancelled a slot, re-armed, or held by its handler.
    IF
        cardinality(array_remove(p_reschedule_event_codes, NULL)) > 0
        OR cardinality(array_remove(p_handler_job_status_codes, NULL)) > 0
        OR cardinality(array_remove(p_final_job_status_codes, NULL)) > 0 THEN
        INSERT INTO {{schema}}.events (
            event_code, created_at_utc, namespace_id,
            entity_code, entity_id,
            definition_id, tenant_id, lineage_root_job_id,
            worker_id, execution_number,
            event_message, details_format_id, details
        )
        SELECT
            k.event_code, now(), j.namespace_id,
            4 /* EntityKind.Job */, r.job_id,
            j.definition_id, j.tenant_id, COALESCE(j.lineage_root_job_id, j.job_id),
            p_leased_by_worker_id, r.execution_number,
            c.event_message,
            CASE WHEN x.details IS NULL THEN 0 /* JobPayloadFormat.None */ ELSE 1 /* JobPayloadFormat.Json */ END,
            convert_to(x.details, 'UTF8')
        FROM unnest(
            p_job_ids, p_execution_numbers, p_reasons, p_reason_facts, p_event_messages,
            p_reschedule_event_codes, p_wait_signal_names, p_handler_job_status_codes, p_final_job_status_codes
        ) AS c (
            job_id, execution_number, reason, reason_facts, event_message,
            reschedule_event_code, wait_signal_name, handler_job_status_code, final_job_status_code
        )
        CROSS JOIN LATERAL (
            SELECT r.job_id, r.execution_number, r.job_status_code
            FROM {{schema}}.jobs_state r
            WHERE r.job_id = c.job_id AND r.execution_number = c.execution_number
            OFFSET 0
        ) r
        CROSS JOIN LATERAL (
            SELECT j.job_id, j.namespace_id, j.definition_id, j.tenant_id, j.lineage_root_job_id, j.event_recording_code
            FROM {{schema}}.jobs j
            WHERE j.job_id = c.job_id
            OFFSET 0
        ) j
        CROSS JOIN LATERAL (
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
                    WHEN c.reschedule_event_code IS NOT NULL AND NOT (c.wait_signal_name IS NOT NULL AND r.job_status_code = 10 /* JobStatus.Ready */)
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
        ) AS k (ord, event_code)
        CROSS JOIN LATERAL (SELECT '{"reason":"' || c.reason || '"' || COALESCE(c.reason_facts, '') || '}' AS details) x
        WHERE c.job_id = ANY (v_done) AND j.event_recording_code = 20 /* EventRecording.Audit */ AND k.event_code IS NOT NULL
        ORDER BY r.job_id, k.ord;
    END IF;

    -- A child that landed terminal sets its latch on the parent and wakes a Suspended parent that waits on it: only
    -- a latch that was Pending releases, so another child landing costs the parent no execution.
    IF v_children IS NOT NULL THEN
        -- The latches need no order: the parents' rows, locked above, keep out every statement that takes more than one.
        SELECT count(*) INTO v_locked_count
        FROM unnest(v_children) AS c (job_id)
        CROSS JOIN LATERAL (
            SELECT j.parent_job_id, j.job_ref
            FROM {{schema}}.jobs j
            WHERE j.job_id = c.job_id
            OFFSET 0
        ) j
        CROSS JOIN LATERAL (
            SELECT 1
            FROM {{schema}}.checkpoints s
            WHERE
                s.job_id = j.parent_job_id
                AND s.checkpoint_kind_code = 50 /* CheckpointKind.Child */
                AND s.checkpoint_name = 'sys.child.' || replace(j.job_ref::text, '-', '')
            FOR UPDATE OF s
        ) locked_rows;

        /* No revival: an Expired latch already resolved the parent's wait TimedOut, so a child landing afterwards writes
           no latch and releases no parent. The audit event still records that it happened. A parent already finished
           takes the latch too, for a restart to read, and is not woken. */
        /* The wait resolved under this same checkpoint lock. */
        WITH settled AS (
            SELECT
                j.parent_job_id,
                r.job_id AS child_job_id,
                j.job_ref AS child_ref,
                r.job_status_code AS child_status,
                r.execution_number AS child_execution,
                c.reason,
                c.event_message,
                -- The landing names the child as its parent named it, how it ended, and the child's own message.
                LEFT(
                    'Child ' || COALESCE('''' || j.idempotency_key || '''', 'job_' || replace(j.job_ref::text, '-', '')) || ' '
                    || CASE r.job_status_code
                        WHEN 100 /* JobStatus.Succeeded */ THEN 'succeeded'
                        WHEN 200 /* JobStatus.Failed */ THEN 'failed'
                        ELSE 'cancelled'
                    END || COALESCE(': ' || c.event_message, '.'),
                    512
                ) AS landing,
                COALESCE(l.checkpoint_status_code = 150 /* CheckpointStatus.Expired */, FALSE) AS latch_expired,
                COALESCE(l.checkpoint_status_code = 10 /* CheckpointStatus.Pending */, FALSE) AS latch_pending,
                pr.job_status_code AS parent_status,
                pr.execution_number AS parent_execution,
                pj.namespace_id,
                COALESCE(pj.lineage_root_job_id, pj.job_id) AS lineage_root_job_id,
                pj.definition_id,
                pj.tenant_id,
                pj.event_recording_code
            FROM unnest(p_job_ids, p_execution_numbers, p_reasons, p_event_messages)
                AS c (job_id, execution_number, reason, event_message)
            CROSS JOIN LATERAL (
                SELECT r.job_id, r.execution_number, r.job_status_code
                FROM {{schema}}.jobs_state r
                WHERE r.job_id = c.job_id AND r.execution_number = c.execution_number
                OFFSET 0
            ) r
            CROSS JOIN LATERAL (
                SELECT j.parent_job_id, j.job_ref, j.idempotency_key
                FROM {{schema}}.jobs j
                WHERE j.job_id = c.job_id
                OFFSET 0
            ) j
            CROSS JOIN LATERAL (
                SELECT pr.job_status_code, pr.execution_number
                FROM {{schema}}.jobs_state pr
                WHERE pr.job_id = j.parent_job_id
                OFFSET 0
            ) pr
            CROSS JOIN LATERAL (
                SELECT pj.job_id, pj.namespace_id, pj.lineage_root_job_id, pj.definition_id, pj.tenant_id, pj.event_recording_code
                FROM {{schema}}.jobs pj
                WHERE pj.job_id = j.parent_job_id
                OFFSET 0
            ) pj
            LEFT JOIN LATERAL (
                SELECT l.checkpoint_status_code
                FROM {{schema}}.checkpoints l
                WHERE
                    l.job_id = j.parent_job_id
                    AND l.checkpoint_kind_code = 50 /* CheckpointKind.Child */
                    AND l.checkpoint_name = 'sys.child.' || replace(j.job_ref::text, '-', '')
                OFFSET 0
            ) l ON true
            WHERE
                c.job_id = ANY (v_children)
                AND r.job_status_code IN (100 /* JobStatus.Succeeded */, 200 /* JobStatus.Failed */, 220 /* JobStatus.Cancelled */)
        ),
        latched AS (
            INSERT INTO {{schema}}.checkpoints (
                job_id, checkpoint_kind_code, checkpoint_name, checkpoint_status_code, value_format_id, value,
                execution_number, created_at_utc, modified_at_utc, version
            )
            SELECT
                s.parent_job_id,
                50 /* CheckpointKind.Child */,
                'sys.child.' || replace(s.child_ref::text, '-', ''),
                110 /* CheckpointStatus.Set */,
                1 /* JobPayloadFormat.Json */,
                -- A failed landing carries its message, so the parent's outcome can say why without reading the child's
                -- timeline.
                convert_to(
                    CASE
                        WHEN s.child_status = 200 /* JobStatus.Failed */ AND s.event_message IS NOT NULL
                            THEN json_build_object(
                                'status', s.child_status, 'executionNumber', s.child_execution, 'failureMessage', s.event_message
                            )
                        ELSE json_build_object('status', s.child_status, 'executionNumber', s.child_execution)
                    END::text,
                    'UTF8'
                ),
                NULL,
                now(),
                now(),
                0
            FROM settled s
            WHERE NOT s.latch_expired
            ON CONFLICT ON CONSTRAINT pk_checkpoints DO UPDATE SET
                checkpoint_status_code = 110 /* CheckpointStatus.Set */,
                value_format_id = EXCLUDED.value_format_id,
                value = EXCLUDED.value,
                execution_number = NULL,
                modified_at_utc = now(),
                version = {{schema}}.checkpoints.version + 1
            RETURNING 1
        ),
        -- The child's reason and message ride the parent's event, the message capped because it can already sit at the
        -- column width.
        raised AS (
            INSERT INTO {{schema}}.events (
                event_code, created_at_utc, namespace_id,
                entity_code, entity_id,
                definition_id, tenant_id, lineage_root_job_id,
                execution_number,
                event_message, details_format_id, details
            )
            SELECT
                22 /* EventCode.JobSignalRaised */, now(), s.namespace_id,
                4 /* EntityKind.Job */, s.parent_job_id,
                s.definition_id, s.tenant_id, s.lineage_root_job_id,
                s.parent_execution,
                CASE
                    WHEN s.latch_expired
                        THEN LEFT(s.landing || ' Child outcome not applied: the wait had already expired.', 512)
                    ELSE s.landing
                END,
                -- The details name the child by its ref and how it ended, beside the reason it ended with.
                1 /* JobPayloadFormat.Json */,
                convert_to(
                    json_strip_nulls(json_build_object(
                        'reason', s.reason,
                        'child', 'job_' || replace(s.child_ref::text, '-', ''),
                        'status', CASE s.child_status
                            WHEN 100 /* JobStatus.Succeeded */ THEN 'succeeded'
                            WHEN 200 /* JobStatus.Failed */ THEN 'failed'
                            ELSE 'cancelled'
                        END
                    ))::text,
                    'UTF8'
                )
            FROM settled s
            WHERE s.event_recording_code = 20 /* EventRecording.Audit */
            ORDER BY s.parent_job_id, s.child_job_id
            RETURNING 1
        ),
        woken AS (
            UPDATE {{schema}}.jobs_state pr
            SET
                job_status_code = 10 /* JobStatus.Ready */,
                next_run_at_utc = now(),
                modified_at_utc = now(),
                version = pr.version + 1
            WHERE
                pr.job_id IN (SELECT s.parent_job_id FROM settled s WHERE s.parent_status = 20 /* JobStatus.Suspended */ AND s.latch_pending)
                AND pr.job_status_code = 20 /* JobStatus.Suspended */
            RETURNING pr.job_id
        ),
        resumed AS (
            INSERT INTO {{schema}}.events (
                event_code, created_at_utc, namespace_id,
                entity_code, entity_id,
                definition_id, tenant_id, lineage_root_job_id,
                execution_number,
                details_format_id, details
            )
            SELECT
                20 /* EventCode.JobResumed */, now(), w.namespace_id,
                4 /* EntityKind.Job */, w.parent_job_id,
                w.definition_id, w.tenant_id, w.lineage_root_job_id,
                w.parent_execution,
                1 /* JobPayloadFormat.Json */, convert_to('{"reason":"signal-released"}', 'UTF8')
            FROM (
                SELECT DISTINCT s.parent_job_id, s.parent_execution, s.namespace_id, s.lineage_root_job_id, s.definition_id, s.tenant_id
                FROM settled s
                WHERE
                    s.parent_status = 20 /* JobStatus.Suspended */
                    AND s.latch_pending
                    AND s.event_recording_code = 20 /* EventRecording.Audit */
            ) w
            RETURNING 1
        )
        SELECT array_agg(s.child_job_id) INTO v_released
        FROM settled s
        WHERE s.parent_status = 20 /* JobStatus.Suspended */ AND s.latch_pending;
    END IF;

    IF cardinality(array_remove(p_final_job_status_codes, NULL)) > 0 OR true = ANY (p_has_schedule) THEN
        /* The envelope settles once: a slot's when the slot lands Idle, Failed, or Cancelled, a charged root's when the
           root lands terminal. */
        /* Each step joins the landed execution, so a stale execution settles, wakes, releases, and pauses nothing. */
        WITH landed AS (
            SELECT
                c.job_id,
                c.execution_number,
                c.succeeded,
                c.final_job_status_code,
                j.job_kind_code,
                j.schedule_id,
                r.job_status_code,
                jd.firing_failure_policy_code,
                jd.definition_status_code
            FROM unnest(p_job_ids, p_execution_numbers, p_succeeded, p_final_job_status_codes)
                AS c (job_id, execution_number, succeeded, final_job_status_code)
            CROSS JOIN LATERAL (
                SELECT j.job_kind_code, j.schedule_id, j.definition_id
                FROM {{schema}}.jobs j
                WHERE j.job_id = c.job_id
                OFFSET 0
            ) j
            INNER JOIN {{schema}}.definitions jd ON jd.definition_id = j.definition_id
            CROSS JOIN LATERAL (
                SELECT r.job_status_code
                FROM {{schema}}.jobs_state r
                WHERE r.job_id = c.job_id AND r.execution_number = c.execution_number
                OFFSET 0
            ) r
            WHERE c.job_id = ANY (v_done)
        ),
        settled AS (
            UPDATE {{schema}}.checkpoints cp
            SET
                checkpoint_status_code = CASE
                    WHEN COALESCE(l.final_job_status_code, l.job_status_code) = 220 /* JobStatus.Cancelled */ THEN 220 /* CheckpointStatus.Cancelled */
                    WHEN COALESCE(l.final_job_status_code, l.job_status_code) = 200 /* JobStatus.Failed */ OR NOT l.succeeded THEN 200 /* CheckpointStatus.Failed */
                    ELSE 100 /* CheckpointStatus.Succeeded */
                END,
                execution_number = l.execution_number,
                modified_at_utc = now(),
                version = cp.version + 1
            FROM landed l
            WHERE
                cp.job_id = l.job_id
                AND cp.checkpoint_kind_code = 60 /* CheckpointKind.Firing */
                AND cp.checkpoint_name = 'sys.firing'
                AND cp.checkpoint_status_code = 10 /* CheckpointStatus.Pending */
                AND (
                    (l.job_kind_code = 20 /* JobKind.Permanent */ AND l.final_job_status_code IN (40 /* JobStatus.Idle */, 200 /* JobStatus.Failed */, 220 /* JobStatus.Cancelled */))
                    OR (l.schedule_id IS NOT NULL AND l.job_status_code IN (100 /* JobStatus.Succeeded */, 200 /* JobStatus.Failed */, 220 /* JobStatus.Cancelled */))
                )
            RETURNING l.schedule_id
        )
        SELECT
            COALESCE(
                array_agg(l.job_id) FILTER (
                    WHERE l.final_job_status_code IN (40 /* JobStatus.Idle */, 200 /* JobStatus.Failed */, 220 /* JobStatus.Cancelled */)
                ),
                ARRAY[]::BIGINT []
            ),
            COALESCE(
                (SELECT array_agg(x.schedule_id) FROM settled x WHERE x.schedule_id IS NOT NULL),
                ARRAY[]::INT4 []
            ),
            COALESCE(
                array_agg(l.job_id) FILTER (
                    WHERE
                        (
                            (l.job_kind_code = 20 /* JobKind.Permanent */ AND l.final_job_status_code = 40 /* JobStatus.Idle */ AND NOT l.succeeded)
                            OR (l.schedule_id IS NOT NULL AND l.job_status_code = 200 /* JobStatus.Failed */)
                        )
                        AND l.firing_failure_policy_code = 20 /* FiringFailurePolicy.Pause */
                        AND l.definition_status_code = 10 /* DefinitionStatus.Active */
                ),
                ARRAY[]::BIGINT []
            )
        INTO v_wake_slots, v_settled_schedules, v_pause_jobs
        FROM landed l;

        IF cardinality(v_wake_slots) > 0 OR cardinality(v_settled_schedules) > 0 OR cardinality(v_pause_jobs) > 0 THEN
            -- Lock every affected schedules_state row in id order before any write to one (docs/sql-internals.md, "Schedule
            -- lock").
            v_locked_schedules := ARRAY(
                SELECT st.schedule_id
                FROM unnest(ARRAY(
                    SELECT js.schedule_id
                    FROM {{schema}}.schedules js
                    WHERE js.job_id = ANY (v_wake_slots)
                    UNION
                    SELECT x.schedule_id
                    FROM unnest(v_settled_schedules) AS x (schedule_id)
                    UNION
                    SELECT js.schedule_id
                    FROM unnest(v_pause_jobs) AS x (job_id)
                    CROSS JOIN LATERAL (
                        SELECT j.job_id, j.schedule_id
                        FROM {{schema}}.jobs j
                        WHERE j.job_id = x.job_id
                        OFFSET 0
                    ) j
                    INNER JOIN {{schema}}.schedules js
                        ON (j.schedule_id IS NOT NULL AND js.schedule_id = j.schedule_id)
                        OR (j.schedule_id IS NULL AND js.job_id = j.job_id)
                    ORDER BY 1
                )) AS k (schedule_id)
                CROSS JOIN LATERAL (
                    SELECT st.schedule_id
                    FROM {{schema}}.schedules_state st
                    WHERE st.schedule_id = k.schedule_id
                    FOR UPDATE OF st
                ) st
            );

            /* The firing failure policy pauses only the failing firing's schedule on PerOccurrence (isolating other tenants)
               and the slot's active schedules on Permanent. */
            /* One write per schedules_state row folds wakes, capacity release, and the policy's park (which wins over a
               wake). */
            WITH policy_paused AS (
                UPDATE {{schema}}.schedules js
                SET
                    schedule_status_code = 30 /* ScheduleStatus.Paused */,
                    paused_until_utc = NULL,
                    pause_message = 'Paused by the firing failure policy: the last firing failed for good.',
                    modified_at_utc = now(),
                    version = js.version + 1
                FROM (
                    SELECT
                        j.job_id, j.namespace_id, j.definition_id, j.tenant_id,
                        COALESCE(j.lineage_root_job_id, j.job_id) AS lineage_root_job_id,
                        j.schedule_id, r.execution_number,
                        row_number() OVER (
                            PARTITION BY j.schedule_id, CASE WHEN j.schedule_id IS NULL THEN j.job_id END
                            ORDER BY j.created_at_utc, j.job_id
                        ) AS rn
                    FROM unnest(v_pause_jobs) AS x (job_id)
                    CROSS JOIN LATERAL (
                        SELECT j.job_id, j.namespace_id, j.definition_id, j.tenant_id, j.lineage_root_job_id, j.schedule_id, j.created_at_utc
                        FROM {{schema}}.jobs j
                        WHERE j.job_id = x.job_id
                        OFFSET 0
                    ) j
                    CROSS JOIN LATERAL (
                        SELECT r.execution_number
                        FROM {{schema}}.jobs_state r
                        WHERE r.job_id = j.job_id
                        OFFSET 0
                    ) r
                ) f
                WHERE
                    ((f.schedule_id IS NOT NULL AND js.schedule_id = f.schedule_id) OR (f.schedule_id IS NULL AND js.job_id = f.job_id))
                    AND js.schedule_status_code = 10 /* ScheduleStatus.Active */
                    AND f.rn = 1
                RETURNING
                    js.schedule_id, js.schedule_name, f.job_id, f.namespace_id, f.definition_id, f.tenant_id,
                    f.lineage_root_job_id, f.execution_number
            ),
            state_written AS (
                UPDATE {{schema}}.schedules_state st
                SET
                    outstanding_count = st.outstanding_count - k.released,
                    next_evaluation_at_utc = CASE
                        WHEN k.paused THEN NULL
                        WHEN
                            (k.slot_wake AND st.evaluation_status_code IN (20 /* ScheduleEvaluationStatus.WaitingForCapacity */, 50 /* ScheduleEvaluationStatus.JobUnavailable */))
                            OR (k.released > 0 AND st.evaluation_status_code = 20 /* ScheduleEvaluationStatus.WaitingForCapacity */)
                            THEN now()
                        ELSE st.next_evaluation_at_utc
                    END,
                    evaluation_status_code = CASE
                        WHEN
                            NOT k.paused
                            AND (
                                (k.slot_wake AND st.evaluation_status_code IN (20 /* ScheduleEvaluationStatus.WaitingForCapacity */, 50 /* ScheduleEvaluationStatus.JobUnavailable */))
                                OR (k.released > 0 AND st.evaluation_status_code = 20 /* ScheduleEvaluationStatus.WaitingForCapacity */)
                            )
                            THEN 10 /* ScheduleEvaluationStatus.Scheduled */
                        ELSE st.evaluation_status_code
                    END,
                    modified_at_utc = now(),
                    version = st.version + 1
                FROM (
                    SELECT u.schedule_id, SUM(u.released) AS released, BOOL_OR(u.paused) AS paused, BOOL_OR(u.slot_wake) AS slot_wake
                    FROM (
                        SELECT js.schedule_id, 0 AS released, false AS paused, true AS slot_wake
                        FROM {{schema}}.schedules js
                        WHERE js.job_id = ANY (v_wake_slots)
                        UNION ALL
                        SELECT x.schedule_id, 1, false, false
                        FROM unnest(v_settled_schedules) AS x (schedule_id)
                        UNION ALL
                        SELECT p.schedule_id, 0, true, false
                        FROM policy_paused p
                    ) u
                    GROUP BY u.schedule_id
                ) k
                WHERE
                    st.schedule_id = k.schedule_id
                    AND (
                        k.released > 0
                        OR k.paused
                        OR (k.slot_wake AND st.evaluation_status_code IN (20 /* ScheduleEvaluationStatus.WaitingForCapacity */, 50 /* ScheduleEvaluationStatus.JobUnavailable */))
                    )
                RETURNING 1
            ),
            policy_events AS (
                INSERT INTO {{schema}}.events (
                    event_code, created_at_utc, namespace_id, entity_code, entity_id,
                    definition_id, tenant_id, lineage_root_job_id, execution_number, event_message, details_format_id, details)
                SELECT
                    37 /* EventCode.SchedulePaused */, now(), p.namespace_id, 4 /* EntityKind.Job */, p.job_id,
                    p.definition_id, p.tenant_id, p.lineage_root_job_id, p.execution_number, 'Paused by the firing failure policy: the last firing failed for good.',
                    1 /* JobPayloadFormat.Json */, convert_to('{"schedule":"' || p.schedule_name || '","reason":"firing-failed"}', 'UTF8')
                FROM policy_paused p
                RETURNING 1
            )
            SELECT (SELECT count(*) FROM state_written) + (SELECT count(*) FROM policy_events) INTO v_locked_count;
        END IF;
    END IF;

    /* A laned job that finished, or that its handler paused, leaves the lane with no runner: the first unfinished
       member by position becomes Ready at its own due instant or now when it is Blocked, and any other head keeps
       the lane. */
    /* The lane lock taken above makes the read and the write one step. */
    IF v_laned IS NOT NULL THEN
        WITH promoted AS (
            UPDATE {{schema}}.jobs_state m
            SET
                job_status_code = 10 /* JobStatus.Ready */,
                next_run_at_utc = GREATEST(m.next_run_at_utc, now()),
                modified_at_utc = now(),
                version = m.version + 1
            FROM (
                SELECT DISTINCT r.lane_id
                FROM unnest(v_laned) AS x (job_id)
                CROSS JOIN LATERAL (
                    SELECT r.lane_id
                    FROM {{schema}}.jobs_state r
                    WHERE
                        r.job_id = x.job_id
                        AND r.job_status_code IN (
                            30 /* JobStatus.Paused */, 100 /* JobStatus.Succeeded */, 200 /* JobStatus.Failed */, 220 /* JobStatus.Cancelled */
                        )
                    OFFSET 0
                ) r
            ) settled
            CROSS JOIN LATERAL (
                SELECT h.job_id, h.job_status_code
                FROM {{schema}}.jobs_state h
                WHERE
                    h.lane_id = settled.lane_id
                    AND h.lane_id IS NOT NULL
                    AND h.job_status_code IN (
                        10 /* JobStatus.Ready */, 15 /* JobStatus.Blocked */, 20 /* JobStatus.Suspended */,
                        30 /* JobStatus.Paused */, 50 /* JobStatus.Executing */
                    )
                ORDER BY h.lane_position
                LIMIT 1
            ) head
            WHERE m.job_id = head.job_id AND head.job_status_code = 15 /* JobStatus.Blocked */ AND m.job_status_code = 15 /* JobStatus.Blocked */
            RETURNING m.lane_id
        )
        SELECT array_agg(p.lane_id) INTO v_promoted FROM promoted p;
    END IF;

    RETURN QUERY
    SELECT
        c.job_id,
        c.execution_number,
        CAST(CASE
            WHEN c.job_id = ANY (v_done) AND r.execution_number = c.execution_number THEN 1 /* CompleteExecutionsAction.Completed */
            WHEN
                r.job_status_code IS NULL
                OR r.job_status_code IN (100 /* JobStatus.Succeeded */, 200 /* JobStatus.Failed */, 220 /* JobStatus.Cancelled */)
                THEN 3 /* CompleteExecutionsAction.AlreadyTerminal */
            WHEN r.leased_by_worker_id IS DISTINCT FROM p_leased_by_worker_id THEN 2 /* CompleteExecutionsAction.NotOwner */
            ELSE 3 /* CompleteExecutionsAction.AlreadyTerminal */
        END AS SMALLINT),
        r.job_status_code,
        r.next_run_at_utc,
        now(),
        CAST(CASE WHEN c.job_id = ANY (v_released) THEN 1 ELSE 0 END AS SMALLINT),
        CAST(CASE WHEN c.job_id = ANY (v_done) AND r.lane_id = ANY (v_promoted) THEN 1 ELSE 0 END AS SMALLINT)
    FROM unnest(p_job_ids, p_execution_numbers) AS c (job_id, execution_number)
    -- A probe per completion, as in the plain path; OFFSET 0 keeps the planner from turning it into a join.
    LEFT JOIN LATERAL (
        SELECT r.execution_number, r.job_status_code, r.leased_by_worker_id, r.next_run_at_utc, r.lane_id
        FROM {{schema}}.jobs_state r
        WHERE r.job_id = c.job_id
        OFFSET 0
    ) r ON true;
END;
$$;
