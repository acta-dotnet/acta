/* The two backlog counters below admit what ClaimJobs claims. Ready keeps its gauge meaning and counts whether
   or not it is due; a Suspended row counts only once its wait has actually expired, or a queue of long approval
   waits would read as backlog that no worker is behind on. */
/* Not shared text with the claim, so the two are must-stay-in-sync twins; change one, change the other. */
/* The claim is an installed routine and this an inline command. */
SELECT
    (
        SELECT COUNT(*)
        FROM {{schema}}.jobs_state r
        WHERE
            -- ix_jobs_state_claim_ready's filter restated whole, so both counters read the claim index.
            r.job_status_code IN (10 /* JobStatus.Ready */, 20 /* JobStatus.Suspended */)
            AND r.next_run_at_utc IS NOT NULL
            AND (r.job_status_code = 10 /* JobStatus.Ready */ OR r.next_run_at_utc <= now())
            AND (
                @p_namespace_name IS NULL
                OR r.namespace_id = (SELECT n.namespace_id FROM {{schema}}.namespaces n WHERE n.namespace_name = @p_namespace_name)
            )
    ) AS ready_count,
    (
        SELECT FLOOR(EXTRACT(EPOCH FROM now() - MIN(r.next_run_at_utc)))::BIGINT
        FROM {{schema}}.jobs_state r
        WHERE
            r.job_status_code IN (10 /* JobStatus.Ready */, 20 /* JobStatus.Suspended */)
            AND r.next_run_at_utc IS NOT NULL
            AND r.next_run_at_utc <= now()
            AND (
                @p_namespace_name IS NULL
                OR r.namespace_id = (SELECT n.namespace_id FROM {{schema}}.namespaces n WHERE n.namespace_name = @p_namespace_name)
            )
    ) AS oldest_ready_age_seconds,
    (
        SELECT COUNT(*)
        FROM {{schema}}.jobs_state r
        WHERE
            r.job_status_code = 50 /* JobStatus.Executing */
            -- ix_jobs_state_worker_inflight's filter restated (ck_jobs_state_inflight_leased holds it for every Executing
            -- row), so the count reads the in-flight rows instead of scanning jobs_state.
            AND r.leased_by_worker_id IS NOT NULL
            AND (
                @p_namespace_name IS NULL
                OR r.namespace_id = (SELECT n.namespace_id FROM {{schema}}.namespaces n WHERE n.namespace_name = @p_namespace_name)
            )
    ) AS executing_count,
    (
        SELECT COUNT(*)
        FROM {{schema}}.jobs_state r
        WHERE
            r.job_status_code = 200 /* JobStatus.Failed */
            AND (
                @p_namespace_name IS NULL
                OR r.namespace_id = (SELECT n.namespace_id FROM {{schema}}.namespaces n WHERE n.namespace_name = @p_namespace_name)
            )
    ) AS failed_count,
    (
        SELECT COUNT(*)
        FROM {{schema}}.alerts a
        WHERE
            a.resolved_at_utc IS NULL
            AND (
                @p_namespace_name IS NULL
                OR a.namespace_id = (SELECT n.namespace_id FROM {{schema}}.namespaces n WHERE n.namespace_name = @p_namespace_name)
            )
    ) AS unresolved_alert_count,
    (
        SELECT COUNT(*)
        FROM {{schema}}.alerts a
        WHERE
            a.resolved_at_utc IS NULL
            AND a.alert_severity_code = 40 /* AlertSeverity.Critical */
            AND (
                @p_namespace_name IS NULL
                OR a.namespace_id = (SELECT n.namespace_id FROM {{schema}}.namespaces n WHERE n.namespace_name = @p_namespace_name)
            )
    ) AS unresolved_critical_alert_count,
    (
        SELECT COUNT(*)
        FROM {{schema}}.workers w
        WHERE
            w.worker_status_code = 200 /* WorkerStatus.Dead */
            AND (
                @p_namespace_name IS NULL
                OR w.namespace_id = (SELECT n.namespace_id FROM {{schema}}.namespaces n WHERE n.namespace_name = @p_namespace_name)
            )
    ) AS dead_worker_count,
    (
        SELECT COUNT(*)
        FROM {{schema}}.workers w
        WHERE
            w.worker_status_code IN (10 /* WorkerStatus.Active */, 80 /* WorkerStatus.Draining */)
            AND w.expires_at_utc < now()
            AND (
                @p_namespace_name IS NULL
                OR w.namespace_id = (SELECT n.namespace_id FROM {{schema}}.namespaces n WHERE n.namespace_name = @p_namespace_name)
            )
    ) AS stale_worker_count,
    (
        SELECT COUNT(*)
        FROM {{schema}}.schedules_state st
        INNER JOIN {{schema}}.schedules s ON s.schedule_id = st.schedule_id
        INNER JOIN {{schema}}.definitions d ON d.definition_id = s.definition_id
        WHERE
            st.next_occurrence_at_utc IS NOT NULL
            AND s.schedule_status_code = 10 /* ScheduleStatus.Active */
            AND d.definition_status_code <> 240 /* DefinitionStatus.Retired */
            AND st.next_occurrence_at_utc <= now() + @p_due_soon_seconds * INTERVAL '1 second'
            AND (
                @p_namespace_name IS NULL
                OR st.namespace_id = (SELECT n.namespace_id FROM {{schema}}.namespaces n WHERE n.namespace_name = @p_namespace_name)
            )
    ) AS due_soon_schedule_count,
    (
        SELECT COALESCE(SUM(w.max_concurrent_executors), 0)
        FROM {{schema}}.workers w
        WHERE
            w.worker_status_code IN (10 /* WorkerStatus.Active */, 80 /* WorkerStatus.Draining */)
            AND w.expires_at_utc >= now()
            AND (
                @p_namespace_name IS NULL
                OR w.namespace_id = (SELECT n.namespace_id FROM {{schema}}.namespaces n WHERE n.namespace_name = @p_namespace_name)
            )
    ) AS executor_capacity,
    (
        SELECT FLOOR(EXTRACT(EPOCH FROM now() - MIN(st.next_occurrence_at_utc)))::BIGINT
        FROM {{schema}}.schedules_state st
        INNER JOIN {{schema}}.schedules s ON s.schedule_id = st.schedule_id
        INNER JOIN {{schema}}.definitions d ON d.definition_id = s.definition_id
        WHERE
            st.next_occurrence_at_utc IS NOT NULL
            AND s.schedule_status_code = 10 /* ScheduleStatus.Active */
            AND d.definition_status_code <> 240 /* DefinitionStatus.Retired */
            AND st.next_occurrence_at_utc <= now()
            -- A schedule that waits for its own jobs to finish is held back, not behind.
            AND st.evaluation_status_code <> 20 /* ScheduleEvaluationStatus.WaitingForCapacity */
            AND (
                @p_namespace_name IS NULL
                OR st.namespace_id = (SELECT n.namespace_id FROM {{schema}}.namespaces n WHERE n.namespace_name = @p_namespace_name)
            )
    ) AS schedule_lag_seconds;
