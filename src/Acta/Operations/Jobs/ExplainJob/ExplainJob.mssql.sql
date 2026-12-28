/* Explain read: the header, the newest steps, and every checkpoint of one Job in one statement, so the
   diagnostic reads one snapshot. row_kind tells them apart (1 the header, 2 a step, 3 a checkpoint); the columns
   of the other kinds are null. No now(); the caller supplies the DB clock. */
/* The nulls are typed in the header branch. */
SELECT
    x.row_kind, x.job_id, x.job_ref, x.job_namespace, x.job_name, x.kind, x.status, x.failure_count,
    x.max_attempts_effective, x.next_run_at_utc, x.leased_by_worker_id, x.lease_expires_at_utc,
    x.worker_deployment_version, x.worker_status, x.worker_last_seen_at_utc, x.latest_reason_message, x.latest_reason_actor,
    x.latest_reason_details_format_id, x.latest_reason_details, x.last_executed_by_worker_version, x.leased_by_worker_ref,
    x.last_executed_by_worker_ref, x.definition_status, x.step_name, x.step_status, x.failure_message,
    x.checkpoint_kind, x.checkpoint_name, x.checkpoint_status, x.due_at_utc, x.child_job_ref, x.child_name, x.failed_executions,
    x.orphaned_executions, x.blocked_behind_job_ref, x.blocked_behind_status
FROM (
    /* The header: job + jobs_state snapshot, the leasing worker's liveness (LEFT JOIN on the lease owner), the
       newest reason on the timeline (a failed, orphaned, or terminally failed attempt, or a Cancelled job's cancel),
       and the worker of the newest event that names one. */
    /* Each walks the job's timeline index newest first and stops at its first match. */
    SELECT
        1 AS row_kind,
        CAST(NULL AS DATETIME2(3)) AS sort_at,
        CAST(NULL AS TINYINT) AS sort_kind,
        CAST(NULL AS VARCHAR(128)) AS sort_name,
        j.job_id,
        j.job_ref,
        ns.namespace_name AS job_namespace,
        jd.definition_name AS job_name,
        j.job_kind_code AS kind,
        r.job_status_code AS status,
        r.failure_count,
        jd.max_attempts_effective,
        r.next_run_at_utc,
        r.leased_by_worker_id,
        r.lease_expires_at_utc,
        w.deployment_version AS worker_deployment_version,
        w.worker_status_code AS worker_status,
        w.last_seen_at_utc AS worker_last_seen_at_utc,
        le.event_message AS latest_reason_message,
        le.actor AS latest_reason_actor,
        le.details_format_id AS latest_reason_details_format_id,
        le.details AS latest_reason_details,
        lxw.deployment_version AS last_executed_by_worker_version,
        w.worker_ref AS leased_by_worker_ref,
        lxw.worker_ref AS last_executed_by_worker_ref,
        jd.definition_status_code AS definition_status,
        CAST(NULL AS VARCHAR(128)) AS step_name,
        CAST(NULL AS TINYINT) AS step_status,
        CAST(NULL AS NVARCHAR(512)) AS failure_message,
        CAST(NULL AS TINYINT) AS checkpoint_kind,
        CAST(NULL AS VARCHAR(128)) AS checkpoint_name,
        CAST(NULL AS TINYINT) AS checkpoint_status,
        CAST(NULL AS DATETIME2(3)) AS due_at_utc,
        CAST(NULL AS UNIQUEIDENTIFIER) AS child_job_ref,
        CAST(NULL AS VARCHAR(128)) AS child_name,
        rc.failed_executions,
        rc.orphaned_executions,
        ahead.job_ref AS blocked_behind_job_ref,
        ahead_state.job_status_code AS blocked_behind_status
    FROM {{schema}}.jobs j
    INNER JOIN {{schema}}.jobs_state r ON r.job_id = j.job_id
    INNER JOIN {{schema}}.namespaces ns ON ns.namespace_id = j.namespace_id
    INNER JOIN {{schema}}.definitions jd ON jd.definition_id = j.definition_id
    LEFT JOIN {{schema}}.workers w ON w.worker_id = r.leased_by_worker_id
    -- A restart ends what an earlier cancel explains: a cancel after it that recorded nothing has no reason.
    OUTER APPLY (
        SELECT TOP (1) e.event_code, e.event_message, e.actor, e.details_format_id, e.details
        FROM {{schema}}.events e
        WHERE
            e.entity_code = 4 /* EntityKind.Job */
            AND e.entity_id = j.job_id
            AND (
                (
                    r.job_status_code = 220 /* JobStatus.Cancelled */
                    AND e.event_code IN (8 /* EventCode.JobCancelled */, 19 /* EventCode.JobRestarted */)
                )
                OR (
                    r.job_status_code <> 220 /* JobStatus.Cancelled */
                    AND e.event_code IN (9 /* EventCode.JobExecutionFailed */, 10 /* EventCode.JobExecutionOrphaned */, 13 /* EventCode.JobFailed */)
                )
            )
        ORDER BY e.created_at_utc DESC, e.event_id DESC
    ) newest
    OUTER APPLY (
        SELECT newest.event_message, newest.actor, newest.details_format_id, newest.details
        WHERE newest.event_code <> 19 /* EventCode.JobRestarted */
    ) le
    OUTER APPLY (
        SELECT TOP (1) e.worker_id
        FROM {{schema}}.events e
        WHERE e.entity_code = 4 /* EntityKind.Job */ AND e.entity_id = j.job_id AND e.worker_id <> 0
        ORDER BY e.created_at_utc DESC, e.event_id DESC
    ) lx
    LEFT JOIN {{schema}}.workers lxw ON lxw.worker_id = lx.worker_id
    /* The attempts this run lost since its last restart: failed ones and ones crash recovery reclaimed. Only a
       Succeeded headline reads them, so any other status skips both reads and answers null. */
    /* Both seek the job's timeline: any other path reads, and without row versioning waits on, the events of every
       namespace. */
    OUTER APPLY (
        SELECT
            SUM(CASE WHEN e.event_code = 9 /* EventCode.JobExecutionFailed */ THEN 1 ELSE 0 END) AS failed_executions,
            SUM(CASE WHEN e.event_code = 10 /* EventCode.JobExecutionOrphaned */ THEN 1 ELSE 0 END) AS orphaned_executions
        FROM {{schema}}.events e WITH (FORCESEEK (ix_events_entity_timeline (entity_code, entity_id)))
        WHERE
            r.job_status_code = 100 /* JobStatus.Succeeded */
            AND e.entity_code = 4 /* EntityKind.Job */
            AND e.entity_id = @p_job_id
            AND e.event_code IN (9 /* EventCode.JobExecutionFailed */, 10 /* EventCode.JobExecutionOrphaned */)
            AND e.execution_number > COALESCE((
                SELECT MAX(rs.execution_number)
                FROM {{schema}}.events rs WITH (FORCESEEK (ix_events_entity_timeline (entity_code, entity_id)))
                WHERE rs.entity_code = 4 /* EntityKind.Job */ AND rs.entity_id = @p_job_id AND rs.event_code = 19 /* EventCode.JobRestarted */
            ), 0)
        GROUP BY e.entity_id
    ) rc
    /* What a Blocked job waits behind, found as GetJob finds it: its lane's running member, else its first older
       unfinished member by position. Any other status reads no lane. */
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
    LEFT JOIN {{schema}}.jobs ahead WITH (FORCESEEK) ON ahead.job_id = head.job_id
    LEFT JOIN {{schema}}.jobs_state ahead_state WITH (FORCESEEK, READCOMMITTEDLOCK, READPAST) ON ahead_state.job_id = head.job_id
    WHERE j.job_id = @p_job_id

    UNION ALL

    -- The Job's newest steps, at most the fetch limit (StepLimit + 1), in creation order.
    SELECT
        2, s.created_at_utc, NULL, s.step_name,
        NULL, NULL, NULL, NULL, NULL, NULL, NULL,
        NULL, NULL, NULL, NULL, NULL, NULL, NULL,
        NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL,
        s.step_name, s.step_status_code, s.failure_message,
        NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL
    FROM (
        SELECT TOP (@p_step_limit) step_name, step_status_code, failure_message, created_at_utc
        FROM {{schema}}.steps
        WHERE job_id = @p_job_id
        ORDER BY created_at_utc DESC, step_name DESC
    ) s

    UNION ALL

    -- Checkpoints of every kind, by kind then name; a child latch names its child, the direct child its name carries.
    SELECT
        3, NULL, c.checkpoint_kind_code, c.checkpoint_name,
        NULL, NULL, NULL, NULL, NULL, NULL, NULL,
        NULL, NULL, NULL, NULL, NULL, NULL, NULL,
        NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL,
        NULL, NULL, NULL,
        c.checkpoint_kind_code, c.checkpoint_name, c.checkpoint_status_code, c.due_at_utc, ch.job_ref, ch.idempotency_key,
        NULL, NULL, NULL, NULL
    FROM {{schema}}.checkpoints c
    LEFT JOIN {{schema}}.jobs ch WITH (FORCESEEK (ux_jobs_ref (job_ref)))
        ON
            c.checkpoint_kind_code = 50 /* CheckpointKind.Child */
            AND ch.parent_job_id = c.job_id
            /* A seek on the child's ref, the latch name's tail, so no sibling row is read. */
            /* Nor is one waited on. */
            AND ch.job_ref = TRY_CAST(
                SUBSTRING(c.checkpoint_name, 11, 8) + '-' + SUBSTRING(c.checkpoint_name, 19, 4) + '-' + SUBSTRING(c.checkpoint_name, 23, 4)
                + '-' + SUBSTRING(c.checkpoint_name, 27, 4) + '-' + SUBSTRING(c.checkpoint_name, 31, 12) AS UNIQUEIDENTIFIER
            )
    WHERE c.job_id = @p_job_id
) x
ORDER BY x.row_kind, x.sort_at, x.sort_kind, x.sort_name;
