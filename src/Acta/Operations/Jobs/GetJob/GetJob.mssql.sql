SELECT
    j.job_id,
    j.job_ref,
    j.job_kind_code AS kind,
    j.lineage_root_job_id,
    lroot.job_ref AS lineage_root_job_ref,
    j.parent_job_id,
    pjob.job_ref AS parent_job_ref,
    j.idempotency_key,
    j.correlation_key,
    ns.namespace_name AS job_namespace,
    jd.definition_name AS job_name,
    r.job_status_code AS status,
    r.job_priority_code AS priority,
    r.execution_number,
    r.failure_count,
    j.input_format_id,
    DATALENGTH(j.input) AS input_byte_length,
    r.result_format_id,
    DATALENGTH(r.result) AS result_byte_length,
    r.next_run_at_utc,
    r.leased_by_worker_id,
    r.lease_expires_at_utc,
    -- An executing job past its lease, judged on the database clock: its holder stopped heartbeating.
    CAST(
        CASE WHEN r.job_status_code = 50 /* JobStatus.Executing */ AND r.lease_expires_at_utc < SYSUTCDATETIME() THEN 1 ELSE 0 END AS BIT
    ) AS lease_lapsed,
    j.concurrency_key,
    r.retention_until_utc,
    j.created_at_utc,
    r.modified_at_utc,
    j.tenant_id,
    t.tenant_name,
    j.definition_id,
    lw.worker_ref AS leased_by_worker_ref,
    r.version,
    lane.lane_name AS lane,
    hjob.job_id AS blocked_behind_job_id,
    hjob.job_ref AS blocked_behind_job_ref,
    -- What a Failed job failed with, from the event of the execution it ended in, so a restarted job never answers
    -- an earlier run's message. Any other status skips the read.
    CASE WHEN r.job_status_code = 200 /* JobStatus.Failed */ THEN (
        SELECT TOP (1) e.event_message
        FROM {{schema}}.events e WITH (FORCESEEK (ix_events_entity_timeline (entity_code, entity_id)))
        WHERE
            e.entity_code = 4 /* EntityKind.Job */
            AND e.entity_id = j.job_id
            AND e.event_code = 13 /* EventCode.JobFailed */
            AND e.execution_number = r.execution_number
        ORDER BY e.created_at_utc DESC, e.event_id DESC
    ) END AS failure_message
FROM {{schema}}.jobs j
INNER JOIN {{schema}}.jobs_state r ON r.job_id = j.job_id
INNER JOIN {{schema}}.namespaces ns ON ns.namespace_id = j.namespace_id
INNER JOIN {{schema}}.definitions jd ON jd.definition_id = j.definition_id
LEFT JOIN {{schema}}.jobs pjob WITH (FORCESEEK) ON pjob.job_id = j.parent_job_id
LEFT JOIN {{schema}}.jobs lroot WITH (FORCESEEK) ON lroot.job_id = j.lineage_root_job_id
LEFT JOIN {{schema}}.tenants t ON t.tenant_id = j.tenant_id
LEFT JOIN {{schema}}.workers lw ON lw.worker_id = r.leased_by_worker_id
LEFT JOIN {{schema}}.lanes lane WITH (NOLOCK) ON lane.lane_id = r.lane_id
/* A Blocked job waits behind its lane's running member, else behind its first older unfinished member by
   position. */
/* The head is applied as a value and then joined, so every read seeks: a join on the expression itself scans
   jobs (docs/sql-internals.md for the lane hint). */
OUTER APPLY (
    SELECT COALESCE(
        (
            SELECT TOP (1) m.job_id
            FROM {{schema}}.jobs_state m WITH (INDEX (ix_jobs_state_lane), FORCESEEK, READCOMMITTEDLOCK, READPAST)
            WHERE
                m.lane_id = r.lane_id
                AND m.lane_id IS NOT NULL
                AND m.job_status_code IN (
                    10 /* JobStatus.Ready */, 20 /* JobStatus.Suspended */,
                    50 /* JobStatus.Executing */
                )
            ORDER BY m.lane_position
        ),
        (
            SELECT TOP (1) m.job_id
            FROM {{schema}}.jobs_state m WITH (INDEX (ix_jobs_state_lane), FORCESEEK, READCOMMITTEDLOCK, READPAST)
            WHERE
                m.lane_id = r.lane_id
                AND m.lane_id IS NOT NULL
                AND m.job_status_code IN (
                    10 /* JobStatus.Ready */, 15 /* JobStatus.Blocked */, 20 /* JobStatus.Suspended */,
                    30 /* JobStatus.Paused */, 50 /* JobStatus.Executing */
                )
                AND m.lane_position < r.lane_position
            ORDER BY m.lane_position
        )
    ) AS job_id
    WHERE r.job_status_code = 15 /* JobStatus.Blocked */
) head
LEFT JOIN {{schema}}.jobs hjob WITH (FORCESEEK) ON hjob.job_id = head.job_id
WHERE j.job_id = @p_job_id;
