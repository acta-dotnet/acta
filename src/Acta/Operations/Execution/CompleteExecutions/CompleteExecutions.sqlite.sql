-- SQLite reuses session-scoped temp tables without DROP TABLE so sqlite_temp_master stays stable.
CREATE TEMP TABLE IF NOT EXISTS _ces_done (
    job_id INTEGER,
    execution_number INTEGER,
    lane_id INTEGER,
    parent_job_id INTEGER,
    latch_name TEXT,
    namespace_id INTEGER,
    lineage_root_job_id INTEGER,
    definition_id INTEGER,
    tenant_id INTEGER,
    event_recording_code INTEGER,
    alerts_enabled INTEGER,
    prior_failure_count INTEGER,
    succeeded INTEGER,
    result_format_id INTEGER,
    result BLOB,
    event_code INTEGER,
    reason TEXT,
    reason_facts TEXT,
    event_message TEXT,
    duration_ms INTEGER,
    wait_ms INTEGER,
    failure_count INTEGER,
    retention_seconds INTEGER,
    reschedule_event_code INTEGER,
    reschedule_delay_seconds INTEGER,
    reschedule_resume_at_utc INTEGER,
    wait_signal_name TEXT,
    handler_job_status_code INTEGER,
    final_job_status_code INTEGER,
    job_next_run_at_utc INTEGER,
    to_status INTEGER,
    now_utc INTEGER,
    sig_state INTEGER,
    sig_due INTEGER,
    parent_status INTEGER,
    latch_state INTEGER,
    head_id INTEGER
);

DELETE FROM temp._ces_done WHERE 1 = 1;

INSERT INTO temp._ces_done
SELECT
    r.job_id,
    r.execution_number,
    r.lane_id,
    j.parent_job_id,
    'sys.child.' || replace(j.job_ref, '-', '') AS latch_name,
    j.namespace_id,
    COALESCE(j.lineage_root_job_id, j.job_id),
    j.definition_id,
    j.tenant_id,
    j.event_recording_code,
    json_extract(c.value, '$.alerts_enabled') AS alerts_enabled,
    r.failure_count AS prior_failure_count,
    json_extract(c.value, '$.succeeded') AS succeeded,
    json_extract(c.value, '$.result_format_id') AS result_format_id,
    CASE
        WHEN json_extract(c.value, '$.result_format_id') <> 0 /* JobPayloadFormat.None */
            THEN COALESCE(substr(@p_results, json_extract(c.value, '$.result_at'), json_extract(c.value, '$.result_length')), X'')
    END AS result,
    json_extract(c.value, '$.event_code') AS event_code,
    json_extract(c.value, '$.reason') AS reason,
    json_extract(c.value, '$.reason_facts') AS reason_facts,
    json_extract(c.value, '$.event_message') AS event_message,
    json_extract(c.value, '$.duration_ms') AS duration_ms,
    json_extract(c.value, '$.wait_ms') AS wait_ms,
    json_extract(c.value, '$.failure_count') AS failure_count,
    json_extract(c.value, '$.retention_seconds') AS retention_seconds,
    json_extract(c.value, '$.reschedule_event_code') AS reschedule_event_code,
    json_extract(c.value, '$.reschedule_delay_seconds') AS reschedule_delay_seconds,
    json_extract(c.value, '$.reschedule_resume_at_utc') AS reschedule_resume_at_utc,
    json_extract(c.value, '$.wait_signal_name') AS wait_signal_name,
    json_extract(c.value, '$.handler_job_status_code') AS handler_job_status_code,
    json_extract(c.value, '$.final_job_status_code') AS final_job_status_code,
    json_extract(c.value, '$.job_next_run_at_utc') AS job_next_run_at_utc,
    CASE
        WHEN json_extract(c.value, '$.wait_signal_name') IS NOT NULL THEN 20 /* JobStatus.Suspended */
        WHEN json_extract(c.value, '$.reschedule_event_code') IS NOT NULL THEN 10 /* JobStatus.Ready */
        WHEN json_extract(c.value, '$.handler_job_status_code') IS NOT NULL THEN json_extract(c.value, '$.handler_job_status_code')
        WHEN json_extract(c.value, '$.final_job_status_code') IS NOT NULL THEN json_extract(c.value, '$.final_job_status_code')
        WHEN json_extract(c.value, '$.succeeded') = 1 THEN 100 /* JobStatus.Succeeded */
        ELSE 200 /* JobStatus.Failed */
    END AS to_status,
    -- One instant for the whole completion, as PostgreSQL's now() and SQL Server's @now give the server providers:
    -- SQLite holds now steady only within a statement, and the script stamps a row across several.
    {{now}} AS now_utc,
    NULL AS sig_state,
    NULL AS sig_due,
    NULL AS parent_status,
    NULL AS latch_state,
    NULL AS head_id
FROM jsonb_each(@p_completions) c
INNER JOIN {{schema}}.jobs_state r ON r.job_id = json_extract(c.value, '$.job_id')
INNER JOIN {{schema}}.jobs j ON j.job_id = r.job_id
WHERE
    r.execution_number = json_extract(c.value, '$.execution_number')
    AND r.job_status_code = 50 /* JobStatus.Executing */
    AND r.leased_by_worker_id = @p_leased_by_worker_id;

-- begin waits
/* The awaited checkpoint is the only place a wait's deadline lives, and a raise that won the race lands the job
   Ready. */
/* A wait with no checkpoint has nothing to wait on, so it lands Ready as one whose raise won the race does. */
UPDATE temp._ces_done
SET
    sig_state = COALESCE(
        (
            SELECT s.checkpoint_status_code FROM {{schema}}.checkpoints s
            WHERE
                s.job_id = temp._ces_done.job_id
                AND s.checkpoint_kind_code IN (20 /* CheckpointKind.Signal */, 50 /* CheckpointKind.Child */)
                AND s.checkpoint_name = temp._ces_done.wait_signal_name
        ),
        110 /* CheckpointStatus.Set */
    ),
    sig_due = (
        SELECT s.due_at_utc FROM {{schema}}.checkpoints s
        WHERE
            s.job_id = temp._ces_done.job_id
            AND s.checkpoint_kind_code IN (20 /* CheckpointKind.Signal */, 50 /* CheckpointKind.Child */)
            AND s.checkpoint_name = temp._ces_done.wait_signal_name
    )
WHERE wait_signal_name IS NOT NULL;

UPDATE temp._ces_done
SET to_status = 10 /* JobStatus.Ready */
WHERE wait_signal_name IS NOT NULL AND sig_state = 110 /* CheckpointStatus.Set */;
-- end waits

-- begin shapes
/* On SQLite the next run goes first, while the row is still Executing: a timer consumed this attempt left it
   NULL, and ck_jobs_state_ready_due holds a Ready row to one. */
UPDATE {{schema}}.jobs_state AS r
SET next_run_at_utc = CASE
    WHEN d.wait_signal_name IS NOT NULL AND d.sig_state = 110 /* CheckpointStatus.Set */ THEN (SELECT now_utc FROM temp._ces_done LIMIT 1)
    WHEN d.wait_signal_name IS NOT NULL THEN d.sig_due
    WHEN d.reschedule_event_code IS NOT NULL THEN COALESCE(d.reschedule_resume_at_utc, (SELECT now_utc FROM temp._ces_done LIMIT 1) + d.reschedule_delay_seconds * 1000)
    -- A handler's pause keeps a next run, which marks it held with its firing outstanding.
    WHEN d.handler_job_status_code = 30 /* JobStatus.Paused */ THEN (SELECT now_utc FROM temp._ces_done LIMIT 1)
    ELSE d.job_next_run_at_utc
END
FROM temp._ces_done d
WHERE
    r.job_id = d.job_id
    AND (d.reschedule_event_code IS NOT NULL OR d.handler_job_status_code IS NOT NULL OR d.final_job_status_code IS NOT NULL);
-- end shapes

UPDATE {{schema}}.jobs_state AS r
SET
    job_status_code = d.to_status,
    next_run_at_utc = CASE
        WHEN d.to_status IN (100 /* JobStatus.Succeeded */, 200 /* JobStatus.Failed */, 220 /* JobStatus.Cancelled */) THEN NULL
        ELSE r.next_run_at_utc
    END,
    failure_count = COALESCE(d.failure_count, r.failure_count),
    leased_by_worker_id = NULL,
    lease_expires_at_utc = NULL,
    retention_until_utc = CASE
        WHEN d.to_status IN (100 /* JobStatus.Succeeded */, 200 /* JobStatus.Failed */, 220 /* JobStatus.Cancelled */)
            THEN COALESCE((SELECT now_utc FROM temp._ces_done LIMIT 1) + d.retention_seconds * 1000, r.retention_until_utc)
        ELSE r.retention_until_utc
    END,
    result_format_id = d.result_format_id,
    result = d.result,
    modified_at_utc = (SELECT now_utc FROM temp._ces_done LIMIT 1),
    version = r.version + 1
FROM temp._ces_done d
WHERE r.job_id = d.job_id;

/* The attempt's own event under the recording gate (EventRecording) plus the alert overlay, which writes a
   one-shot's success past attempt 1, since a restart zeroes the count yet the success must resolve what the
   failure opened; a recurring fire keeps the recovery rule, or every idle tick would write. */
/* Details are fixed words and names, so the JSON needs no escaping. */
INSERT INTO {{schema}}.events (
    event_code, created_at_utc, namespace_id, entity_code, entity_id,
    definition_id, tenant_id, lineage_root_job_id, worker_id, execution_number, duration_ms, wait_ms,
    event_message, details_format_id, details)
SELECT
    x.event_code, (SELECT now_utc FROM temp._ces_done LIMIT 1), x.namespace_id, 4 /* EntityKind.Job */, x.job_id,
    x.definition_id, x.tenant_id, x.lineage_root_job_id, @p_leased_by_worker_id, x.execution_number,
    x.duration_ms, x.wait_ms,
    -- A yield carries no sentence: the job's event below says what the job did.
    CASE WHEN x.event_code <> 12 /* EventCode.JobExecutionYielded */ THEN x.event_message END,
    CASE WHEN x.details IS NULL THEN 0 /* JobPayloadFormat.None */ ELSE 1 /* JobPayloadFormat.Json */ END,
    CAST(x.details AS BLOB)
FROM (
    SELECT
        d.*,
        NULLIF(
            '{'
            || substr(
                COALESCE(
                    CASE
                        WHEN d.event_code = 9 /* EventCode.JobExecutionFailed */
                            THEN ',"to":"' || CASE d.to_status
                                WHEN 10 /* JobStatus.Ready */ THEN 'ready'
                                WHEN 20 /* JobStatus.Suspended */ THEN 'suspended'
                                WHEN 30 /* JobStatus.Paused */ THEN 'paused'
                                WHEN 40 /* JobStatus.Idle */ THEN 'idle'
                            END || '"'
                        WHEN d.event_code = 12 /* EventCode.JobExecutionYielded */
                            THEN ',"outcome":"' || CASE
                                WHEN d.reschedule_event_code = 25 /* EventCode.JobSuspended */ THEN 'suspended'
                                WHEN d.reschedule_event_code = 23 /* EventCode.JobSlept */ THEN 'slept'
                                WHEN d.reschedule_event_code IS NOT NULL THEN 'rescheduled'
                                WHEN d.handler_job_status_code = 30 /* JobStatus.Paused */ THEN 'paused'
                                ELSE 'cancelled'
                            END || '"'
                    END,
                    ''
                )
                || COALESCE(',"reason":"' || d.reason || '"', '')
                || COALESCE(d.reason_facts, ''),
                2
            )
            || '}',
            '{}'
        ) AS details
    FROM temp._ces_done d
) x
WHERE
    x.event_recording_code = 20 /* EventRecording.Audit */
    OR (
        x.event_recording_code = 10 /* EventRecording.Failures */
        AND (
            x.event_code IN (9 /* EventCode.JobExecutionFailed */, 13 /* EventCode.JobFailed */)
            OR (x.event_code = 11 /* EventCode.JobExecutionSucceeded */ AND x.prior_failure_count > 0)
        )
    )
    OR (
        x.alerts_enabled = 1
        AND x.event_code = 11 /* EventCode.JobExecutionSucceeded */
        AND x.execution_number > 1
        AND x.final_job_status_code IS NULL
    );

-- begin shapes
/* At Audit each shape also says what it did: held or cancelled a slot, re-armed, or held by its handler. */
INSERT INTO {{schema}}.events (
    event_code, created_at_utc, namespace_id, entity_code, entity_id,
    definition_id, tenant_id, lineage_root_job_id, worker_id, execution_number,
    event_message, details_format_id, details)
SELECT
    k.shape_code, (SELECT now_utc FROM temp._ces_done LIMIT 1), k.namespace_id, 4 /* EntityKind.Job */, k.job_id,
    k.definition_id, k.tenant_id, k.lineage_root_job_id, @p_leased_by_worker_id, k.execution_number,
    k.event_message,
    CASE WHEN k.reason IS NULL THEN 0 /* JobPayloadFormat.None */ ELSE 1 /* JobPayloadFormat.Json */ END,
    CAST('{"reason":"' || k.reason || '"' || COALESCE(k.reason_facts, '') || '}' AS BLOB)
FROM (
    SELECT
        d.*,
        n.ord,
        CASE n.ord
            -- A slot held by its handler, or cancelled by it; a settled firing needs no shape event beside the attempt's.
            WHEN 1 THEN CASE d.final_job_status_code
                WHEN 30 /* JobStatus.Paused */ THEN 16 /* EventCode.JobPaused */
                WHEN 220 /* JobStatus.Cancelled */ THEN 8 /* EventCode.JobCancelled */
            END
            -- A wait whose signal had already arrived landed Ready and re-armed nothing.
            WHEN 2 THEN CASE
                WHEN d.reschedule_event_code IS NOT NULL AND NOT (d.wait_signal_name IS NOT NULL AND d.to_status = 10 /* JobStatus.Ready */)
                    THEN d.reschedule_event_code
            END
            ELSE CASE
                WHEN d.handler_job_status_code = 220 /* JobStatus.Cancelled */ THEN 8 /* EventCode.JobCancelled */
                WHEN d.handler_job_status_code = 30 /* JobStatus.Paused */ THEN 16 /* EventCode.JobPaused */
            END
        END AS shape_code
    FROM temp._ces_done d
    CROSS JOIN (SELECT 1 AS ord UNION ALL SELECT 2 UNION ALL SELECT 3) n
    WHERE d.event_recording_code = 20 /* EventRecording.Audit */
) k
WHERE k.shape_code IS NOT NULL
ORDER BY k.job_id, k.ord;
-- end shapes

-- begin children
/* A child that landed terminal sets its latch on the parent and wakes a Suspended parent that waits on it: only
   a latch that was Pending releases, so another child landing costs the parent no execution. */
/* No revival: an Expired latch already resolved the parent's wait TimedOut, so a child landing afterwards writes
   no latch and releases no parent. The audit event still records that it happened. A parent already finished
   takes the latch too, for a restart to read, and is not woken. */
/* On SQLite parent_status is set only when the parent still exists. */
UPDATE temp._ces_done
SET
    parent_status = (SELECT pr.job_status_code FROM {{schema}}.jobs_state pr WHERE pr.job_id = temp._ces_done.parent_job_id),
    latch_state = (
        SELECT l.checkpoint_status_code FROM {{schema}}.checkpoints l
        WHERE
            l.job_id = temp._ces_done.parent_job_id
            AND l.checkpoint_kind_code = 50 /* CheckpointKind.Child */
            AND l.checkpoint_name = temp._ces_done.latch_name
    )
WHERE
    parent_job_id IS NOT NULL
    AND to_status IN (100 /* JobStatus.Succeeded */, 200 /* JobStatus.Failed */, 220 /* JobStatus.Cancelled */);

INSERT INTO {{schema}}.checkpoints (
    job_id, checkpoint_kind_code, checkpoint_name, checkpoint_status_code, value_format_id, value,
    execution_number, created_at_utc, modified_at_utc, version
)
SELECT
    d.parent_job_id,
    50 /* CheckpointKind.Child */,
    d.latch_name,
    110 /* CheckpointStatus.Set */,
    1 /* JobPayloadFormat.Json */,
    -- A failed landing carries its message, so the parent's outcome can say why without reading the child's
    -- timeline.
    CAST(
        CASE
            WHEN d.to_status = 200 /* JobStatus.Failed */ AND d.event_message IS NOT NULL
                THEN json_object('status', d.to_status, 'executionNumber', d.execution_number, 'failureMessage', d.event_message)
            ELSE json_object('status', d.to_status, 'executionNumber', d.execution_number)
        END AS BLOB
    ),
    NULL,
    (SELECT now_utc FROM temp._ces_done LIMIT 1),
    (SELECT now_utc FROM temp._ces_done LIMIT 1),
    0
FROM temp._ces_done d
WHERE
    d.parent_status IS NOT NULL
    AND (d.latch_state IS NULL OR d.latch_state <> 150 /* CheckpointStatus.Expired */)
ON CONFLICT (job_id, checkpoint_kind_code, checkpoint_name) DO UPDATE SET
    checkpoint_status_code = 110 /* CheckpointStatus.Set */,
    value_format_id = excluded.value_format_id,
    value = excluded.value,
    execution_number = NULL,
    modified_at_utc = (SELECT now_utc FROM temp._ces_done LIMIT 1),
    version = {{schema}}.checkpoints.version + 1;

UPDATE {{schema}}.jobs_state
SET
    job_status_code = 10 /* JobStatus.Ready */,
    next_run_at_utc = (SELECT now_utc FROM temp._ces_done LIMIT 1),
    modified_at_utc = (SELECT now_utc FROM temp._ces_done LIMIT 1),
    version = version + 1
WHERE
    job_status_code = 20 /* JobStatus.Suspended */
    AND job_id IN (
        SELECT d.parent_job_id
        FROM temp._ces_done d
        WHERE
            d.parent_status = 20 /* JobStatus.Suspended */
            AND d.latch_state = 10 /* CheckpointStatus.Pending */
    );

/* The raised event goes once per child, then the resumed event once per parent. */
/* The child's reason and message ride the parent's event, the message capped because it can already sit at the
   column width. */
INSERT INTO {{schema}}.events (
    event_code, created_at_utc, namespace_id, entity_code, entity_id,
    definition_id, tenant_id, lineage_root_job_id, execution_number,
    event_message, details_format_id, details)
SELECT
    22 /* EventCode.JobSignalRaised */, (SELECT now_utc FROM temp._ces_done LIMIT 1), pj.namespace_id, 4 /* EntityKind.Job */, d.parent_job_id,
    pj.definition_id, pj.tenant_id, COALESCE(pj.lineage_root_job_id, pj.job_id), pr.execution_number,
    -- The landing names the child as its parent named it, how it ended, and the child's own message.
    substr(
        'Child ' || COALESCE('''' || ch.idempotency_key || '''', 'job_' || replace(ch.job_ref, '-', '')) || ' '
        || CASE d.to_status
            WHEN 100 /* JobStatus.Succeeded */ THEN 'succeeded'
            WHEN 200 /* JobStatus.Failed */ THEN 'failed'
            ELSE 'cancelled'
        END || COALESCE(': ' || d.event_message, '.')
        || CASE WHEN d.latch_state = 150 /* CheckpointStatus.Expired */ THEN ' Child outcome not applied: the wait had already expired.' ELSE '' END,
        1,
        512
    ),
    /* The details name the child by its ref and how it ended, beside the reason it ended with. */
    /* SQLite's json_patch drops a null. */
    1 /* JobPayloadFormat.Json */,
    CAST(
        json_patch(
            '{}',
            json_object(
                'reason', d.reason,
                'child', 'job_' || replace(ch.job_ref, '-', ''),
                'status', CASE d.to_status
                    WHEN 100 /* JobStatus.Succeeded */ THEN 'succeeded'
                    WHEN 200 /* JobStatus.Failed */ THEN 'failed'
                    ELSE 'cancelled'
                END
            )
        ) AS BLOB
    )
FROM temp._ces_done d
INNER JOIN {{schema}}.jobs ch ON ch.job_id = d.job_id
INNER JOIN {{schema}}.jobs pj ON pj.job_id = d.parent_job_id
INNER JOIN {{schema}}.jobs_state pr ON pr.job_id = d.parent_job_id
WHERE
    d.parent_status IS NOT NULL
    AND pj.event_recording_code = 20 /* EventRecording.Audit */
UNION ALL
SELECT DISTINCT
    20 /* EventCode.JobResumed */, (SELECT now_utc FROM temp._ces_done LIMIT 1), pj.namespace_id, 4 /* EntityKind.Job */, d.parent_job_id,
    pj.definition_id, pj.tenant_id, COALESCE(pj.lineage_root_job_id, pj.job_id), pr.execution_number,
    NULL, 1 /* JobPayloadFormat.Json */, CAST('{"reason":"signal-released"}' AS BLOB)
FROM temp._ces_done d
INNER JOIN {{schema}}.jobs pj ON pj.job_id = d.parent_job_id
INNER JOIN {{schema}}.jobs_state pr ON pr.job_id = d.parent_job_id
WHERE
    d.parent_status = 20 /* JobStatus.Suspended */
    AND d.latch_state = 10 /* CheckpointStatus.Pending */
    AND pj.event_recording_code = 20 /* EventRecording.Audit */;
-- end children

-- begin recurring
/* The envelope settles once: a slot's when the slot lands Idle, Failed, or Cancelled, a charged root's when the
   root lands terminal. */
/* SQLite's one writer makes the Pending envelopes read here the rows the update below moves. */
CREATE TEMP TABLE IF NOT EXISTS _ces_settled (
    job_id INTEGER,
    execution_number INTEGER,
    schedule_id INTEGER,
    checkpoint_status_code INTEGER
);

DELETE FROM temp._ces_settled WHERE 1 = 1;

INSERT INTO temp._ces_settled
SELECT
    d.job_id,
    d.execution_number,
    j.schedule_id,
    CASE
        WHEN d.to_status = 220 /* JobStatus.Cancelled */ THEN 220 /* CheckpointStatus.Cancelled */
        WHEN d.to_status = 200 /* JobStatus.Failed */ OR d.succeeded = 0 THEN 200 /* CheckpointStatus.Failed */
        ELSE 100 /* CheckpointStatus.Succeeded */
    END AS checkpoint_status_code
FROM temp._ces_done d
INNER JOIN {{schema}}.jobs j ON j.job_id = d.job_id
INNER JOIN {{schema}}.checkpoints cp
    ON cp.job_id = d.job_id AND cp.checkpoint_kind_code = 60 /* CheckpointKind.Firing */ AND cp.checkpoint_name = 'sys.firing'
WHERE
    cp.checkpoint_status_code = 10 /* CheckpointStatus.Pending */
    AND (
        (j.job_kind_code = 20 /* JobKind.Permanent */ AND d.to_status IN (40 /* JobStatus.Idle */, 200 /* JobStatus.Failed */, 220 /* JobStatus.Cancelled */))
        OR (j.schedule_id IS NOT NULL AND d.to_status IN (100 /* JobStatus.Succeeded */, 200 /* JobStatus.Failed */, 220 /* JobStatus.Cancelled */))
    );

UPDATE {{schema}}.checkpoints AS cp
SET
    checkpoint_status_code = s.checkpoint_status_code,
    execution_number = s.execution_number,
    modified_at_utc = (SELECT now_utc FROM temp._ces_done LIMIT 1),
    version = cp.version + 1
FROM temp._ces_settled s
WHERE
    cp.job_id = s.job_id
    AND cp.checkpoint_kind_code = 60 /* CheckpointKind.Firing */
    AND cp.checkpoint_name = 'sys.firing';

/* The firing failure policy pauses only the failing firing's schedule on PerOccurrence (isolating other tenants)
   and the slot's active schedules on Permanent. */
/* A failed firing is a spent budget back to Idle, or a charged root Failed; a held or stopped slot is not one.
   Two in a batch pause each once. */
CREATE TEMP TABLE IF NOT EXISTS _ces_policy_paused (
    schedule_id INTEGER,
    schedule_name TEXT,
    job_id INTEGER,
    namespace_id INTEGER,
    definition_id INTEGER,
    tenant_id INTEGER,
    lineage_root_job_id INTEGER,
    execution_number INTEGER
);

DELETE FROM temp._ces_policy_paused WHERE 1 = 1;

INSERT INTO temp._ces_policy_paused
SELECT f.schedule_id, f.schedule_name, f.job_id, f.namespace_id, f.definition_id, f.tenant_id, f.lineage_root_job_id,
    f.execution_number
FROM (
    SELECT js.schedule_id, js.schedule_name, j.job_id, j.namespace_id, j.definition_id, j.tenant_id,
        COALESCE(j.lineage_root_job_id, j.job_id) AS lineage_root_job_id, d.execution_number,
        ROW_NUMBER() OVER (PARTITION BY js.schedule_id ORDER BY j.created_at_utc, j.job_id) AS rn
    FROM temp._ces_done d
    INNER JOIN {{schema}}.jobs j ON j.job_id = d.job_id
    INNER JOIN {{schema}}.definitions jd ON jd.definition_id = j.definition_id
    INNER JOIN {{schema}}.schedules js
        ON (j.schedule_id IS NOT NULL AND js.schedule_id = j.schedule_id)
        OR (j.schedule_id IS NULL AND js.job_id = j.job_id)
    WHERE
        (
            (j.job_kind_code = 20 /* JobKind.Permanent */ AND d.to_status = 40 /* JobStatus.Idle */ AND d.succeeded = 0)
            OR (j.schedule_id IS NOT NULL AND d.to_status = 200 /* JobStatus.Failed */)
        )
        AND jd.firing_failure_policy_code = 20 /* FiringFailurePolicy.Pause */
        AND jd.definition_status_code = 10 /* DefinitionStatus.Active */
        AND js.schedule_status_code = 10 /* ScheduleStatus.Active */
) f
WHERE f.rn = 1;

UPDATE {{schema}}.schedules
SET
    schedule_status_code = 30 /* ScheduleStatus.Paused */,
    paused_until_utc = NULL,
    pause_message = 'Paused by the firing failure policy: the last firing failed for good.',
    modified_at_utc = (SELECT now_utc FROM temp._ces_done LIMIT 1),
    version = version + 1
WHERE schedule_id IN (SELECT p.schedule_id FROM temp._ces_policy_paused p);

/* A permanent slot that landed Idle, Failed, or Cancelled settled its firing, so every member schedule parked on
   the slot evaluates again; completion never moves a cursor. A charged root releases its schedule's capacity for
   the envelope it settled above, and wakes the schedule when it waited for that capacity. */
/* One write per schedules_state row folds wakes, capacity release, and the policy's park (which wins over a
   wake). */
UPDATE {{schema}}.schedules_state AS st
SET
    outstanding_count = st.outstanding_count - k.released,
    next_evaluation_at_utc = CASE
        WHEN k.paused = 1 THEN NULL
        WHEN
            (k.slot_wake = 1 AND st.evaluation_status_code IN (20 /* ScheduleEvaluationStatus.WaitingForCapacity */, 50 /* ScheduleEvaluationStatus.JobUnavailable */))
            OR (k.released > 0 AND st.evaluation_status_code = 20 /* ScheduleEvaluationStatus.WaitingForCapacity */)
            THEN (SELECT now_utc FROM temp._ces_done LIMIT 1)
        ELSE st.next_evaluation_at_utc
    END,
    evaluation_status_code = CASE
        WHEN
            (k.slot_wake = 1 AND st.evaluation_status_code IN (20 /* ScheduleEvaluationStatus.WaitingForCapacity */, 50 /* ScheduleEvaluationStatus.JobUnavailable */))
            OR (k.released > 0 AND st.evaluation_status_code = 20 /* ScheduleEvaluationStatus.WaitingForCapacity */)
            THEN 10 /* ScheduleEvaluationStatus.Scheduled */
        ELSE st.evaluation_status_code
    END,
    modified_at_utc = (SELECT now_utc FROM temp._ces_done LIMIT 1),
    version = st.version + 1
FROM (
    SELECT u.schedule_id, SUM(u.released) AS released, MAX(u.paused) AS paused, MAX(u.slot_wake) AS slot_wake
    FROM (
        SELECT js.schedule_id, 0 AS released, 0 AS paused, 1 AS slot_wake
        FROM temp._ces_done d
        INNER JOIN {{schema}}.jobs j ON j.job_id = d.job_id
        INNER JOIN {{schema}}.schedules js ON js.job_id = d.job_id
        WHERE
            d.to_status IN (40 /* JobStatus.Idle */, 200 /* JobStatus.Failed */, 220 /* JobStatus.Cancelled */)
            AND j.job_kind_code = 20 /* JobKind.Permanent */
        UNION ALL
        SELECT s.schedule_id, 1, 0, 0
        FROM temp._ces_settled s
        WHERE s.schedule_id IS NOT NULL
        UNION ALL
        SELECT p.schedule_id, 0, 1, 0
        FROM temp._ces_policy_paused p
    ) u
    GROUP BY u.schedule_id
) k
WHERE
    st.schedule_id = k.schedule_id
    AND (
        k.released > 0
        OR k.paused = 1
        OR (k.slot_wake = 1 AND st.evaluation_status_code IN (20 /* ScheduleEvaluationStatus.WaitingForCapacity */, 50 /* ScheduleEvaluationStatus.JobUnavailable */))
    );

INSERT INTO {{schema}}.events (
    event_code, created_at_utc, namespace_id, entity_code, entity_id,
    definition_id, tenant_id, lineage_root_job_id, execution_number, event_message, details_format_id, details)
SELECT
    37 /* EventCode.SchedulePaused */, (SELECT now_utc FROM temp._ces_done LIMIT 1), p.namespace_id, 4 /* EntityKind.Job */, p.job_id,
    p.definition_id, p.tenant_id, p.lineage_root_job_id, p.execution_number, 'Paused by the firing failure policy: the last firing failed for good.',
    1 /* JobPayloadFormat.Json */, CAST('{"schedule":"' || p.schedule_name || '","reason":"firing-failed"}' AS BLOB)
FROM temp._ces_policy_paused p;

DELETE FROM temp._ces_policy_paused WHERE 1 = 1;

DELETE FROM temp._ces_settled WHERE 1 = 1;
-- end recurring

-- begin lanes
/* A laned job that finished, or that its handler paused, leaves the lane with no runner: the first unfinished
   member by position becomes Ready at its own due instant or now when it is Blocked, and any other head keeps
   the lane. */
UPDATE temp._ces_done
SET head_id = (
    SELECT CASE WHEN h.job_status_code = 15 /* JobStatus.Blocked */ THEN h.job_id END
    FROM {{schema}}.jobs_state h
    WHERE
        h.job_id = (
            SELECT m.job_id
            FROM {{schema}}.jobs_state m
            WHERE
                m.lane_id = temp._ces_done.lane_id
                AND m.job_status_code IN (
                    10 /* JobStatus.Ready */, 15 /* JobStatus.Blocked */, 20 /* JobStatus.Suspended */,
                    30 /* JobStatus.Paused */, 50 /* JobStatus.Executing */
                )
            ORDER BY m.lane_position
            LIMIT 1
        )
)
WHERE
    lane_id IS NOT NULL
    AND to_status IN (30 /* JobStatus.Paused */, 100 /* JobStatus.Succeeded */, 200 /* JobStatus.Failed */, 220 /* JobStatus.Cancelled */);

UPDATE {{schema}}.jobs_state
SET
    job_status_code = 10 /* JobStatus.Ready */,
    next_run_at_utc = MAX(next_run_at_utc, (SELECT now_utc FROM temp._ces_done LIMIT 1)),
    modified_at_utc = (SELECT now_utc FROM temp._ces_done LIMIT 1),
    version = version + 1
WHERE job_id IN (SELECT d.head_id FROM temp._ces_done d);
-- end lanes

/* SQLite runs one writer at a time, so no landing waits for another transaction and the answer reads no row from
   before one's commit. */
SELECT
    json_extract(c.value, '$.job_id') AS job_id,
    json_extract(c.value, '$.execution_number') AS execution_number,
    CASE
        WHEN d.job_id IS NOT NULL THEN 1 /* CompleteExecutionsAction.Completed */
        WHEN
            r.job_status_code IS NULL
            OR r.job_status_code IN (100 /* JobStatus.Succeeded */, 200 /* JobStatus.Failed */, 220 /* JobStatus.Cancelled */)
            THEN 3 /* CompleteExecutionsAction.AlreadyTerminal */
        WHEN r.leased_by_worker_id IS NULL OR r.leased_by_worker_id <> @p_leased_by_worker_id
            THEN 2 /* CompleteExecutionsAction.NotOwner */
        ELSE 3 /* CompleteExecutionsAction.AlreadyTerminal */
    END AS action,
    r.job_status_code AS final_job_status_code,
    r.next_run_at_utc AS final_next_run_at_utc,
    {{now}} AS db_now,
    CASE WHEN d.parent_status = 20 /* JobStatus.Suspended */ AND d.latch_state = 10 /* CheckpointStatus.Pending */ THEN 1 ELSE 0 END AS parent_released,
    CASE WHEN d.head_id IS NOT NULL THEN 1 ELSE 0 END AS lane_promoted
FROM jsonb_each(@p_completions) c
LEFT JOIN temp._ces_done d
    ON d.job_id = json_extract(c.value, '$.job_id') AND d.execution_number = json_extract(c.value, '$.execution_number')
LEFT JOIN {{schema}}.jobs_state r ON r.job_id = json_extract(c.value, '$.job_id');

DELETE FROM temp._ces_done WHERE 1 = 1;
