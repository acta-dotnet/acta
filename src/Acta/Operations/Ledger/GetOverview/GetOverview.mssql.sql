DECLARE @now DATETIME2(7) = SYSUTCDATETIME();
/* Dueness compares at the columns' DATETIME2(3) precision: enqueue rounds stamps up to 0.5 ms into
   the future, so a full-precision @now can transiently see a just-enqueued Ready row as not yet due
   (ready_count would include it while oldest_ready_age_seconds missed it). */
DECLARE @due_now DATETIME2(3) = @now;
DECLARE @ns_id INT = NULL;

IF @p_namespace_name IS NOT NULL
    BEGIN
        SELECT @ns_id = namespace_id
        FROM {{schema}}.namespaces WITH (FORCESEEK (ux_namespaces_name (namespace_name)))
        WHERE namespace_name = @p_namespace_name;
    END;

/* The two backlog counters below admit what claim_jobs claims. Ready keeps its gauge meaning and
   counts whether or not it is due; a Suspended row counts only once its wait has actually expired, or
   a queue of long approval waits would read as backlog that no worker is behind on. */
/* Not shared text - claim_jobs is an installed routine and this is an inline command - so the two
   are must-stay-in-sync twins; change one, change the other. */
-- Every count reads dirty: an operator's overview takes no lock and never waits on an open enqueue, deploy, or another
-- namespace's writes, and it may count a row another transaction has not committed yet.
SELECT
    (
        SELECT COUNT_BIG(*)
        FROM {{schema}}.jobs_state r WITH (NOLOCK)
        WHERE
            -- ix_jobs_state_claim_ready's filter restated whole, so both counters read the claim index.
            r.job_status_code IN (10 /* JobStatusCode.Ready */, 20 /* JobStatusCode.Suspended */)
            AND r.next_run_at_utc IS NOT NULL
            AND (r.job_status_code = 10 /* JobStatusCode.Ready */ OR r.next_run_at_utc <= @due_now)
            AND (@p_namespace_name IS NULL OR r.namespace_id = @ns_id)
    ) AS ready_count,
    (
        SELECT CAST(DATEDIFF(SECOND, MIN(r.next_run_at_utc), @now) AS BIGINT)
        FROM {{schema}}.jobs_state r WITH (NOLOCK)
        WHERE
            r.job_status_code IN (10 /* JobStatusCode.Ready */, 20 /* JobStatusCode.Suspended */)
            AND r.next_run_at_utc IS NOT NULL
            AND r.next_run_at_utc <= @due_now
            AND (@p_namespace_name IS NULL OR r.namespace_id = @ns_id)
    ) AS oldest_ready_age_seconds,
    (
        SELECT COUNT_BIG(*)
        FROM {{schema}}.jobs_state r WITH (NOLOCK)
        WHERE
            r.job_status_code = 50 /* JobStatusCode.Executing */
            -- ix_jobs_state_worker_inflight's filter restated (ck_jobs_state_inflight_leased holds it for every Executing
            -- row), so the count reads the in-flight rows instead of scanning jobs_state.
            AND r.leased_by_worker_id IS NOT NULL
            AND (@p_namespace_name IS NULL OR r.namespace_id = @ns_id)
    ) AS executing_count,
    (
        SELECT COUNT_BIG(*)
        FROM {{schema}}.jobs_state r WITH (NOLOCK)
        WHERE
            r.job_status_code = 200 /* JobStatusCode.Failed */
            AND (@p_namespace_name IS NULL OR r.namespace_id = @ns_id)
    ) AS failed_count,
    (
        SELECT COUNT_BIG(*)
        FROM {{schema}}.alerts a WITH (NOLOCK)
        WHERE
            a.resolved_at_utc IS NULL
            AND (@p_namespace_name IS NULL OR a.namespace_id = @ns_id)
    ) AS unresolved_alert_count,
    (
        SELECT COUNT_BIG(*)
        FROM {{schema}}.alerts a WITH (NOLOCK)
        WHERE
            a.resolved_at_utc IS NULL
            AND a.alert_severity_code = 40 /* AlertSeverityCode.Critical */
            AND (@p_namespace_name IS NULL OR a.namespace_id = @ns_id)
    ) AS unresolved_critical_alert_count,
    (
        SELECT COUNT_BIG(*)
        FROM {{schema}}.workers w WITH (NOLOCK)
        WHERE
            w.worker_status_code = 200 /* WorkerStatusCode.Dead */
            AND (@p_namespace_name IS NULL OR w.namespace_id = @ns_id)
    ) AS dead_worker_count,
    (
        SELECT COUNT_BIG(*)
        FROM {{schema}}.workers w WITH (NOLOCK)
        WHERE
            w.worker_status_code IN (10 /* WorkerStatusCode.Active */, 80 /* WorkerStatusCode.Draining */)
            AND w.expires_at_utc < @now
            AND (@p_namespace_name IS NULL OR w.namespace_id = @ns_id)
    ) AS stale_worker_count,
    (
        SELECT COUNT_BIG(*)
        FROM {{schema}}.schedules_state st WITH (NOLOCK)
        INNER JOIN {{schema}}.schedules s WITH (NOLOCK) ON s.schedule_id = st.schedule_id
        INNER JOIN {{schema}}.definitions d WITH (NOLOCK) ON d.definition_id = s.definition_id
        WHERE
            st.next_occurrence_at_utc IS NOT NULL
            AND s.schedule_status_code = 10 /* ScheduleStatusCode.Active */
            AND d.definition_status_code <> 240 /* DefinitionStatusCode.Retired */
            AND st.next_occurrence_at_utc <= DATEADD(SECOND, @p_due_soon_seconds, @now)
            AND (@p_namespace_name IS NULL OR st.namespace_id = @ns_id)
    ) AS due_soon_schedule_count,
    (
        SELECT COALESCE(SUM(CAST(w.max_concurrent_executors AS BIGINT)), 0)
        FROM {{schema}}.workers w WITH (NOLOCK)
        WHERE
            w.worker_status_code IN (10 /* WorkerStatusCode.Active */, 80 /* WorkerStatusCode.Draining */)
            AND w.expires_at_utc >= @now
            AND (@p_namespace_name IS NULL OR w.namespace_id = @ns_id)
    ) AS executor_capacity,
    (
        SELECT CAST(DATEDIFF(SECOND, MIN(st.next_occurrence_at_utc), @now) AS BIGINT)
        FROM {{schema}}.schedules_state st WITH (NOLOCK)
        INNER JOIN {{schema}}.schedules s WITH (NOLOCK) ON s.schedule_id = st.schedule_id
        INNER JOIN {{schema}}.definitions d WITH (NOLOCK) ON d.definition_id = s.definition_id
        WHERE
            st.next_occurrence_at_utc IS NOT NULL
            AND s.schedule_status_code = 10 /* ScheduleStatusCode.Active */
            AND d.definition_status_code <> 240 /* DefinitionStatusCode.Retired */
            AND st.next_occurrence_at_utc <= @due_now
            -- A schedule that waits for its own jobs to finish is held back, not behind.
            AND st.evaluation_status_code <> 20 /* ScheduleEvaluationStatusCode.WaitingForCapacity */
            AND (@p_namespace_name IS NULL OR st.namespace_id = @ns_id)
    ) AS schedule_lag_seconds
OPTION (RECOMPILE);
