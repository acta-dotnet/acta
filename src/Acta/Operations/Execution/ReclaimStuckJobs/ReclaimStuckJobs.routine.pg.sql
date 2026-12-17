CREATE OR REPLACE FUNCTION {{schema}}.reclaim_stuck_jobs(
    p_namespace_id INT4,
    p_batch_size INT4,
    p_after_worker_id INT4,
    p_after_job_id BIGINT,
    p_schedule_lock_key INT4
)
RETURNS TABLE (
    job_id BIGINT, to_status SMALLINT, parent_job_id BIGINT, job_ref UUID, lane_repaired SMALLINT, after_worker_id INT4
)
LANGUAGE plpgsql
AS $$
DECLARE
    v_lanes BIGINT [] := '{}';
    v_stranded BIGINT [] := '{}';
    v_repaired BIGINT [] := '{}';
    v_window BIGINT [] := '{}';
    v_batch BIGINT [] := '{}';
    v_last_worker INT4;
    v_candidates BIGINT [] := '{}';
    v_reclaimed_jobs BIGINT [] := '{}';
    v_idle_slots BIGINT [] := '{}';
    v_settled_schedules INT4 [] := '{}';
    v_pause_jobs BIGINT [] := '{}';
    v_locked_schedules INT4 [];
    v_min_lane BIGINT;
    v_max_lane BIGINT;
    v_start_lane BIGINT;
    v_lane_id BIGINT;
    v_head_id BIGINT;
    v_head_status SMALLINT;
    v_promoted_id BIGINT;
    v_locked_count BIGINT;
BEGIN
    -- The namespace's schedule lock, shared, before any row lock (docs/sql-internals.md, "Schedule lock"): a reclaim
    -- settles firings as a completion does, so it waits out a registration, a retire, an override or a suspension.
    SELECT count(locked_rows.locked) INTO v_locked_count
    FROM (SELECT pg_advisory_xact_lock_shared(p_schedule_lock_key, p_namespace_id) AS locked) locked_rows;

    /* A pass visits at most 1,000 of the namespace's lanes from a random lane id with wrap, seeks each head, and
       repairs at most 100 stranded ones in visiting order; a stranded lane's first unfinished member by position is
       Blocked. Every lane is visited eventually. */
    /* PostgreSQL seeks each head through ix_jobs_state_lane. */
    SELECT min(l.lane_id), max(l.lane_id) INTO v_min_lane, v_max_lane FROM {{schema}}.lanes l;
    IF v_max_lane IS NOT NULL THEN
        v_start_lane := v_min_lane + floor(random() * (v_max_lane - v_min_lane + 1)::FLOAT8)::BIGINT;
        v_window := ARRAY(
            SELECT l.lane_id
            FROM {{schema}}.lanes l
            WHERE l.namespace_id = p_namespace_id AND l.lane_id >= v_start_lane
            ORDER BY l.lane_id
            LIMIT 1000
        );
        v_window := v_window || ARRAY(
            SELECT l.lane_id
            FROM {{schema}}.lanes l
            WHERE l.namespace_id = p_namespace_id AND l.lane_id < v_start_lane
            ORDER BY l.lane_id
            LIMIT 1000 - cardinality(v_window)
        );
        v_stranded := ARRAY(
            SELECT w.lane_id
            FROM unnest(v_window) WITH ORDINALITY AS w (lane_id, ord)
            CROSS JOIN LATERAL (
                SELECT m.job_status_code
                FROM {{schema}}.jobs_state m
                WHERE
                    m.lane_id = w.lane_id
                    AND m.lane_id IS NOT NULL
                    AND m.job_status_code IN (
                        10 /* JobStatus.Ready */, 15 /* JobStatus.Blocked */, 20 /* JobStatus.Suspended */,
                        30 /* JobStatus.Paused */, 50 /* JobStatus.Executing */
                    )
                ORDER BY m.lane_position
                LIMIT 1
            ) h
            WHERE
                h.job_status_code = 15 /* JobStatus.Blocked */
                AND NOT EXISTS (
                    SELECT 1
                    FROM {{schema}}.jobs_state o
                    WHERE
                        o.lane_id = w.lane_id
                        AND o.lane_id IS NOT NULL
                        AND o.job_status_code IN (
                            10 /* JobStatus.Ready */, 20 /* JobStatus.Suspended */,
                            50 /* JobStatus.Executing */
                        )
                )
            ORDER BY w.ord
            LIMIT 100
        );
    END IF;

    /* At most one batch of stuck rows a call, in the in-flight index's order after the cursor
       (ReclaimStuckJobsCommand.BatchSize). */
    /* They are read here without locks and judged again under their locks below. */
    SELECT
        COALESCE(array_agg(k.job_id ORDER BY k.worker_id, k.job_id), ARRAY[]::BIGINT []) AS batch_job_ids,
        max(k.worker_id) AS last_worker_id
    INTO v_batch, v_last_worker
    FROM (
        SELECT r.job_id, r.leased_by_worker_id AS worker_id
        FROM {{schema}}.jobs_state r
        WHERE
            r.job_status_code = 50 /* JobStatus.Executing */
            -- ix_jobs_state_worker_inflight's filter restated: a partial index serves only a query that states it.
            AND r.leased_by_worker_id IS NOT NULL
            AND r.lease_expires_at_utc < now()
            AND r.namespace_id = p_namespace_id
            AND (r.leased_by_worker_id, r.job_id) > (p_after_worker_id, p_after_job_id)
        ORDER BY r.leased_by_worker_id, r.job_id
        LIMIT p_batch_size
    ) k;

    /* Lock order: the stuck rows' lanes and the stranded lanes in id order, then the jobs_state rows
       (docs/sql-internals.md, "Lane lock order"). A lane another transaction holds is skipped, and its stuck rows
       and repair wait for a later pass. */
    /* On CockroachDB each lane is written back as it is locked ("A read after a lock"). */
    v_candidates := v_stranded || array_remove(ARRAY(
        SELECT r.lane_id
        FROM {{schema}}.jobs_state r
        WHERE r.job_id = ANY (v_batch)
    ), NULL);
    IF current_setting('crdb_version', true) IS NOT NULL THEN
        WITH locked AS (
            SELECT l.lane_id
            FROM {{schema}}.lanes l
            WHERE l.lane_id = ANY (v_candidates)
            ORDER BY l.lane_id
            FOR UPDATE SKIP LOCKED
        ),
        written AS (
            UPDATE {{schema}}.lanes l
            SET last_position = l.last_position
            FROM locked k
            WHERE l.lane_id = k.lane_id
            RETURNING l.lane_id
        )
        SELECT COALESCE(array_agg(w.lane_id ORDER BY w.lane_id), ARRAY[]::BIGINT []) INTO v_lanes
        FROM written w;
    ELSE
        SELECT COALESCE(array_agg(k.lane_id ORDER BY k.lane_id), ARRAY[]::BIGINT []) INTO v_lanes
        FROM (
            SELECT l.lane_id
            FROM {{schema}}.lanes l
            WHERE l.lane_id = ANY (v_candidates)
            ORDER BY l.lane_id
            FOR UPDATE SKIP LOCKED
        ) k;
    END IF;
    v_stranded := ARRAY(SELECT s.lane_id FROM unnest(v_stranded) AS s (lane_id) WHERE s.lane_id = ANY (v_lanes));

    /* Each worker a stuck row names is stamped as its Orphaned event is written, so the purge keeps it while that
       event lasts. */
    /* The stamp is that event's instant. Workers lock in id order before any jobs_state row, the order the heartbeat
       takes them. */
    UPDATE {{schema}}.workers w
    SET
        modified_at_utc = now(),
        version = w.version + 1
    FROM (
        SELECT w0.worker_id
        FROM unnest(ARRAY(
            SELECT DISTINCT r.leased_by_worker_id
            FROM {{schema}}.jobs_state r
            WHERE
                r.job_id = ANY (v_batch)
                AND r.job_status_code = 50 /* JobStatus.Executing */
                AND r.lease_expires_at_utc < now()
                AND (r.lane_id IS NULL OR r.lane_id = ANY (v_lanes))
            ORDER BY r.leased_by_worker_id
        )) AS x (worker_id)
        CROSS JOIN LATERAL (
            SELECT w0.worker_id
            FROM {{schema}}.workers w0
            WHERE w0.worker_id = x.worker_id
            FOR UPDATE OF w0
        ) w0
    ) k
    WHERE w.worker_id = k.worker_id;

    -- The walk read without locks, so each stranded lane is re-read under its lock and repaired only when its first
    -- unfinished member by position is still Blocked and no member runs.
    FOR v_i IN 1 .. cardinality(v_stranded)
    LOOP
        v_lane_id := v_stranded[v_i];
        LOOP
            v_head_id := NULL;
            v_head_status := NULL;

            SELECT m.job_id AS head_job_id, m.job_status_code INTO v_head_id, v_head_status
            FROM {{schema}}.jobs_state m
            WHERE
                m.lane_id = v_lane_id
                AND m.lane_id IS NOT NULL
                AND m.job_status_code IN (
                    10 /* JobStatus.Ready */, 15 /* JobStatus.Blocked */, 20 /* JobStatus.Suspended */,
                    30 /* JobStatus.Paused */, 50 /* JobStatus.Executing */
                )
            ORDER BY m.lane_position
            LIMIT 1;

            EXIT WHEN v_head_status IS DISTINCT FROM 15 /* JobStatus.Blocked */;
            EXIT WHEN EXISTS (
                SELECT 1
                FROM {{schema}}.jobs_state o
                WHERE
                    o.lane_id = v_lane_id
                    AND o.lane_id IS NOT NULL
                    AND o.job_status_code IN (
                        10 /* JobStatus.Ready */, 20 /* JobStatus.Suspended */,
                        50 /* JobStatus.Executing */
                    )
            );

            UPDATE {{schema}}.jobs_state pr
            SET
                job_status_code = 10 /* JobStatus.Ready */,
                next_run_at_utc = GREATEST(pr.next_run_at_utc, now()),
                modified_at_utc = now(),
                version = pr.version + 1
            WHERE
                pr.job_id = v_head_id
                AND pr.job_status_code = 15 /* JobStatus.Blocked */
            RETURNING pr.job_id AS promoted_job_id INTO v_promoted_id;

            IF v_promoted_id IS NOT NULL THEN
                v_repaired := v_repaired || v_head_id;
                EXIT;
            END IF;
        END LOOP;
    END LOOP;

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
        details)
    SELECT
        20 /* EventCode.JobResumed */,
        now(),
        j.namespace_id,
        4 /* EntityKind.Job */,
        j.job_id,
        j.definition_id,
        j.tenant_id,
        COALESCE(j.lineage_root_job_id, j.job_id),
        r.execution_number,
        'Lane had no live head; crash recovery released its lowest Blocked member.',
        1 /* JobPayloadFormat.Json */,
        convert_to('{"reason":"lane-repaired"}', 'UTF8')
    FROM {{schema}}.jobs j
    INNER JOIN {{schema}}.jobs_state r ON r.job_id = j.job_id
    WHERE j.job_id = ANY (v_repaired);

    WITH stuck AS (
        SELECT
            r.job_id,
            r.execution_number,
            COALESCE(j.lineage_root_job_id, j.job_id) AS lineage_root_job_id,
            j.definition_id,
            j.tenant_id,
            j.event_recording_code,
            r.leased_by_worker_id AS worker_id,
            -- Saturates at 32767, the ceiling WorkerFinalizer.FailureCountCeiling names; registration caps MaxAttempts
            -- there.
            CASE WHEN r.failure_count >= 32767 THEN 32767 ELSE r.failure_count + 1 END AS new_failure_count,
            jd.max_attempts_effective AS max_attempts,
            jd.retention_seconds_effective AS retention_seconds,
            -- The job was parked on THIS checkpoint: the suspend copied its due into next_run_at_utc, so the equality names
            -- the wait this attempt woke for, and an unbounded wait (NULL due) matches nothing. Expired by this attempt: a
            -- later one replays past it and is charged.
            EXISTS (
                SELECT 1
                FROM {{schema}}.checkpoints c
                WHERE
                    c.job_id = r.job_id
                    AND c.checkpoint_kind_code IN (20 /* CheckpointKind.Signal */, 50 /* CheckpointKind.Child */)
                    AND c.checkpoint_status_code = 150 /* CheckpointStatus.Expired */
                    AND c.due_at_utc = r.next_run_at_utc
                    AND c.execution_number = r.execution_number
            ) AS wait_resolved,
            -- A slot's spent budget returns it to Idle with its firing settled Failed, never to Failed itself.
            j.job_kind_code = 20 /* JobKind.Permanent */ AS is_slot,
            jd.firing_failure_policy_code = 20 /* FiringFailurePolicy.Pause */
                AND jd.definition_status_code = 10 /* DefinitionStatus.Active */ AS pause_on_fail
        FROM {{schema}}.jobs_state r
        INNER JOIN {{schema}}.jobs j ON j.job_id = r.job_id
        INNER JOIN {{schema}}.definitions jd ON jd.definition_id = j.definition_id
        WHERE
            r.job_id = ANY (v_batch)
            AND r.job_status_code = 50 /* JobStatus.Executing */
            AND r.lease_expires_at_utc < now()
            AND (r.lane_id IS NULL OR r.lane_id = ANY (v_lanes))
        FOR UPDATE OF r SKIP LOCKED
    ),
    reclaimed AS (
        -- Budget-neutral for a resolved wait: the surviving path would have ended this attempt at no cost, so the job
        -- goes back to Suspended on the same past deadline, unclaimed and uncharged, and the replay lands whatever
        -- outcome the waiting overload chooses.
        UPDATE {{schema}}.jobs_state r
        SET
            job_status_code = CASE
                WHEN s.wait_resolved THEN 20 /* JobStatus.Suspended */
                WHEN s.new_failure_count >= s.max_attempts
                    THEN CASE WHEN s.is_slot THEN 40 /* JobStatus.Idle */ ELSE 200 /* JobStatus.Failed */ END
                ELSE 10 /* JobStatus.Ready */ END,
            failure_count = CASE WHEN s.wait_resolved
                THEN r.failure_count
                ELSE s.new_failure_count END,
            next_run_at_utc = CASE
                WHEN s.wait_resolved THEN r.next_run_at_utc
                WHEN s.new_failure_count >= s.max_attempts THEN NULL
                ELSE now() END,
            leased_by_worker_id = NULL,
            lease_expires_at_utc = NULL,
            retention_until_utc = CASE WHEN NOT s.wait_resolved AND NOT s.is_slot AND s.new_failure_count >= s.max_attempts
                THEN now() + s.retention_seconds * INTERVAL '1 second'
                ELSE r.retention_until_utc END,
            modified_at_utc = now(),
            version = r.version + 1
        FROM stuck s
        JOIN {{schema}}.jobs j ON j.job_id = s.job_id
        WHERE r.job_id = s.job_id
        RETURNING
            r.job_id, j.namespace_id, r.execution_number, COALESCE(j.lineage_root_job_id, j.job_id) AS lineage_root_job_id,
            j.definition_id, j.tenant_id, s.worker_id, r.job_status_code AS new_status, s.event_recording_code,
            j.parent_job_id, j.job_ref, j.schedule_id, s.pause_on_fail
    ),
    -- An orphaned attempt that spent the budget is the job failing for good; any other lands Ready or back on its
    -- wait. Every recording level records it in this transaction, so the projector meets every lease-loss transition
    -- it alerts on.
    event_insert AS (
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
            details)
        SELECT
            CASE WHEN r.new_status = 200 /* JobStatus.Failed */ THEN 13 /* EventCode.JobFailed */ ELSE 10 /* EventCode.JobExecutionOrphaned */ END,
            now(),
            r.namespace_id,
            4 /* EntityKind.Job */,
            r.job_id,
            r.definition_id,
            r.tenant_id,
            r.lineage_root_job_id,
            r.worker_id,
            r.execution_number,
            -- Suspended is reachable only through the resolved-wait arm above, so the landed status is what tells the two
            -- messages apart.
            CASE WHEN r.new_status = 20 /* JobStatus.Suspended */
                THEN 'Worker lease expired while an expired wait was resolving; re-armed on the same deadline with no attempt charged.'
                ELSE 'Worker lease expired; reclaimed by crash recovery.' END,
            1 /* JobPayloadFormat.Json */,
            convert_to(
                CASE r.new_status
                    WHEN 200 /* JobStatus.Failed */ THEN '{"reason":"lease-expired"}'
                    WHEN 40 /* JobStatus.Idle */ THEN '{"reason":"lease-expired","to":"idle"}'
                    WHEN 20 /* JobStatus.Suspended */ THEN '{"reason":"lease-expired","to":"suspended"}'
                    ELSE '{"reason":"lease-expired","to":"ready"}'
                END,
                'UTF8'
            )
        FROM reclaimed r
        RETURNING 1
    ),
    -- A lost attempt that spent the budget settles the firing Failed: a slot's, which wakes the members parked on
    -- the slot, or a charged root's, which releases its schedule's capacity.
    settled AS (
        UPDATE {{schema}}.checkpoints cp
        SET
            checkpoint_status_code = 200 /* CheckpointStatus.Failed */,
            execution_number = NULL,
            modified_at_utc = now(),
            version = cp.version + 1
        FROM reclaimed r
        WHERE
            cp.job_id = r.job_id
            AND cp.checkpoint_kind_code = 60 /* CheckpointKind.Firing */
            AND cp.checkpoint_name = 'sys.firing'
            AND cp.checkpoint_status_code = 10 /* CheckpointStatus.Pending */
            AND (r.new_status = 40 /* JobStatus.Idle */ OR (r.new_status = 200 /* JobStatus.Failed */ AND r.schedule_id IS NOT NULL))
        RETURNING r.schedule_id
    )
    SELECT
        COALESCE(array_agg(r.job_id), ARRAY[]::BIGINT []),
        COALESCE(array_agg(r.job_id) FILTER (WHERE r.new_status = 40 /* JobStatus.Idle */), ARRAY[]::BIGINT []),
        COALESCE(
            (SELECT array_agg(x.schedule_id) FROM settled x WHERE x.schedule_id IS NOT NULL),
            ARRAY[]::INT4 []
        ),
        COALESCE(
            array_agg(r.job_id) FILTER (
                WHERE
                    r.pause_on_fail
                    AND (r.new_status = 40 /* JobStatus.Idle */ OR (r.new_status = 200 /* JobStatus.Failed */ AND r.schedule_id IS NOT NULL))
            ),
            ARRAY[]::BIGINT []
        ),
        (SELECT count(*) FROM event_insert)
    INTO v_reclaimed_jobs, v_idle_slots, v_settled_schedules, v_pause_jobs, v_locked_count
    FROM reclaimed r;

    IF cardinality(v_idle_slots) > 0 OR cardinality(v_settled_schedules) > 0 OR cardinality(v_pause_jobs) > 0 THEN
        -- Lock every affected schedules_state row in id order before any write to one (docs/sql-internals.md, "Schedule
        -- lock").
        v_locked_schedules := ARRAY(
            SELECT st.schedule_id
            FROM unnest(ARRAY(
                SELECT js.schedule_id
                FROM {{schema}}.schedules js
                WHERE js.job_id = ANY (v_idle_slots)
                UNION
                SELECT x.schedule_id
                FROM unnest(v_settled_schedules) AS x (schedule_id)
                UNION
                SELECT js.schedule_id
                FROM {{schema}}.schedules js
                INNER JOIN {{schema}}.jobs j
                    ON (j.schedule_id IS NOT NULL AND js.schedule_id = j.schedule_id)
                    OR (j.schedule_id IS NULL AND js.job_id = j.job_id)
                WHERE j.job_id = ANY (v_pause_jobs)
                ORDER BY 1
            )) AS k (schedule_id)
            CROSS JOIN LATERAL (
                SELECT st.schedule_id
                FROM {{schema}}.schedules_state st
                WHERE st.schedule_id = k.schedule_id
                FOR UPDATE OF st
            ) st
        );

        -- A lost attempt that spent the budget is a firing that failed for good: the definition's firing failure policy
        -- applies as it does on a completion, pausing only the owning schedule for a per-occurrence root and the slot's
        -- schedules for a permanent slot.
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
                FROM {{schema}}.jobs j
                INNER JOIN {{schema}}.jobs_state r ON r.job_id = j.job_id
                WHERE j.job_id = ANY (v_pause_jobs)
            ) f
            WHERE
                ((f.schedule_id IS NOT NULL AND js.schedule_id = f.schedule_id) OR (f.schedule_id IS NULL AND js.job_id = f.job_id))
                AND js.schedule_status_code = 10 /* ScheduleStatus.Active */
                AND f.rn = 1
            RETURNING
                js.schedule_id, js.schedule_name, f.job_id, f.namespace_id, f.definition_id, f.tenant_id,
                f.lineage_root_job_id, f.execution_number
        ),
        -- One write per schedule state, since a row updated twice in one statement keeps only one of the updates: the
        -- wake of a slot's parked members or of a schedule waiting for a root's capacity, the capacity each envelope
        -- settled above releases, and the policy's park, which wins over a wake.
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
                    WHERE js.job_id = ANY (v_idle_slots)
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

    IF cardinality(v_reclaimed_jobs) > 0 THEN
        RETURN QUERY
        SELECT r.job_id, r.job_status_code, j.parent_job_id, j.job_ref, 0::SMALLINT, NULL::INT4
        FROM {{schema}}.jobs_state r
        INNER JOIN {{schema}}.jobs j ON j.job_id = r.job_id
        WHERE r.job_id = ANY (v_reclaimed_jobs);
    END IF;

    /* A head reclaimed to Failed hands its lane to the first unfinished member by position when that member is
       Blocked and no member runs; a head re-armed Ready keeps its lane. */
    /* Promotion runs under the lane lock and re-reads rather than trusting an update that matched nothing. */
    FOR v_i IN 1 .. cardinality(v_lanes)
    LOOP
        v_lane_id := v_lanes[v_i];
        LOOP
            v_head_id := NULL;
            v_head_status := NULL;

            SELECT m.job_id AS head_job_id, m.job_status_code INTO v_head_id, v_head_status
            FROM {{schema}}.jobs_state m
            WHERE
                m.lane_id = v_lane_id
                AND m.lane_id IS NOT NULL
                AND m.job_status_code IN (
                    10 /* JobStatus.Ready */, 15 /* JobStatus.Blocked */, 20 /* JobStatus.Suspended */,
                    30 /* JobStatus.Paused */, 50 /* JobStatus.Executing */
                )
            ORDER BY m.lane_position
            LIMIT 1;

            EXIT WHEN v_head_status IS DISTINCT FROM 15 /* JobStatus.Blocked */;
            EXIT WHEN EXISTS (
                SELECT 1
                FROM {{schema}}.jobs_state o
                WHERE
                    o.lane_id = v_lane_id
                    AND o.lane_id IS NOT NULL
                    AND o.job_status_code IN (
                        10 /* JobStatus.Ready */, 20 /* JobStatus.Suspended */,
                        50 /* JobStatus.Executing */
                    )
            );

            UPDATE {{schema}}.jobs_state pr
            SET
                job_status_code = 10 /* JobStatus.Ready */,
                next_run_at_utc = GREATEST(pr.next_run_at_utc, now()),
                modified_at_utc = now(),
                version = pr.version + 1
            WHERE
                pr.job_id = v_head_id
                AND pr.job_status_code = 15 /* JobStatus.Blocked */
            RETURNING pr.job_id AS promoted_job_id INTO v_promoted_id;

            EXIT WHEN v_promoted_id IS NOT NULL;
        END LOOP;
    END LOOP;

    RETURN QUERY
    SELECT x.job_id, 10 /* JobStatus.Ready */::SMALLINT, NULL::BIGINT, NULL::UUID, 1::SMALLINT, NULL::INT4
    FROM unnest(v_repaired) AS x (job_id);

    -- A full batch answers the last row it read, its job and its worker, so the next call reads on past it.
    IF cardinality(v_batch) = p_batch_size THEN
        RETURN QUERY
        SELECT v_batch[p_batch_size], NULL::SMALLINT, NULL::BIGINT, NULL::UUID, 0::SMALLINT, v_last_worker;
    END IF;
END;
$$;
