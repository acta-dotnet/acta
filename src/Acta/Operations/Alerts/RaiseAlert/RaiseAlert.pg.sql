/* A fenced raise locks its jobs_state row first: the lock order is jobs_state, jobs, alerts
   (docs/sql-internals.md, "Job lock order" and "Alert lock order"), so a handler's raise cannot invert against a
   cancel, a pause, a purge or an input update. */
/* One batch, one transaction; only the final SELECT selects a column. */
SELECT FROM set_config(
    'acta.raise_alert_fenced',
    CASE
        WHEN @p_execution_number::BIGINT IS NOT NULL
            AND NOT EXISTS (
                SELECT 1
                FROM (
                    SELECT r.job_id
                    FROM {{schema}}.jobs_state r
                    WHERE
                        r.job_id = @p_job_id
                        AND r.job_status_code = 50 /* JobStatus.Executing */
                        AND r.execution_number = @p_execution_number
                        AND r.leased_by_worker_id IS NOT DISTINCT FROM @p_leased_by_worker_id
                    FOR SHARE
                ) owner_lock
            )
            THEN '1'
        ELSE ''
    END,
    true
);

-- The job row is locked after jobs_state and before any of its alert rows, as retention's job sweep and
-- resolve_alerts lock it (docs/sql-internals.md, "Alert lock order"), so a raise waits out a delete of its job
-- rather than deadlocking with it or landing an alert on the deleted job.
SELECT FROM (
    SELECT j.job_id
    FROM {{schema}}.jobs j
    WHERE j.job_id = @p_job_id AND current_setting('acta.raise_alert_fenced') <> '1'
    FOR SHARE
) raise_alert_lock;

-- An unknown namespace or job, or a superseded execution fence, is refused before anything is written.
SELECT FROM set_config(
    'acta.raise_alert_unknown',
    CASE
        WHEN NOT EXISTS (SELECT 1 FROM {{schema}}.namespaces n WHERE n.namespace_name = @p_namespace_name) THEN 'namespace'
        WHEN current_setting('acta.raise_alert_fenced') = '1' THEN 'fenced'
        WHEN @p_job_id::BIGINT IS NOT NULL AND NOT EXISTS (SELECT 1 FROM {{schema}}.jobs j WHERE j.job_id = @p_job_id) THEN 'job'
        ELSE ''
    END,
    true
);

DO $$
BEGIN
    IF current_setting('acta.raise_alert_unknown') = 'namespace' THEN
        RAISE EXCEPTION 'raise_alert: unknown namespace';
    END IF;
    IF current_setting('acta.raise_alert_unknown') = 'job' THEN
        RAISE EXCEPTION 'ACTA:ALERT_UNKNOWN_JOB:raise_alert: unknown job id' USING ERRCODE = 'P0001';
    END IF;
    IF current_setting('acta.raise_alert_unknown') = 'fenced' THEN
        RAISE EXCEPTION 'ACTA:EXECUTION_FENCED:raise_alert: the job is no longer executing this attempt.' USING ERRCODE = 'P0001';
    END IF;
END
$$;

-- The identity's open row, locked before the upsert below writes it (docs/sql-internals.md, "Alert lock order").
SELECT FROM (
    SELECT a.alert_id
    FROM {{schema}}.alerts a
    WHERE
        a.namespace_id = (SELECT n.namespace_id FROM {{schema}}.namespaces n WHERE n.namespace_name = @p_namespace_name)
        AND a.deduplication_key = @p_deduplication_key
        AND a.resolved_at_utc IS NULL
    FOR UPDATE
) raise_alert_lock;

INSERT INTO {{schema}}.alerts (
    namespace_id,
    alert_ref,
    job_id,
    job_ref,
    alert_severity_code,
    alert_kind_code,
    title,
    alert_message,
    channel_name,
    deduplication_key,
    occurrence_count,
    last_projected_execution_number,
    delivery_status_code,
    retry_count,
    created_at_utc,
    modified_at_utc,
    version)
SELECT
    ns.namespace_id,
    @p_alert_ref,
    @p_job_id,
    (SELECT j.job_ref FROM {{schema}}.jobs j WHERE j.job_id = @p_job_id),
    @p_alert_severity_code,
    @p_alert_kind_code,
    @p_title,
    @p_alert_message,
    @p_channel_name,
    @p_deduplication_key,
    1,
    @p_source_execution_number,
    @p_delivery_status_code,
    0,
    now(),
    now(),
    0
FROM {{schema}}.namespaces ns
WHERE
    ns.namespace_name = @p_namespace_name
    /* Ghost guard: a failure replayed after its incident closed must not open one behind the events this identity
       has already absorbed, which is why it compares against every row of the identity, not just an open one. */
    /* NULL, hence never blocking, for a raise carrying no event or no key. */
    AND NOT EXISTS (
        SELECT 1
        FROM {{schema}}.alerts g
        WHERE
            g.namespace_id = ns.namespace_id
            AND g.deduplication_key = @p_deduplication_key
            AND g.last_projected_execution_number >= @p_source_execution_number
    )
-- One OPEN row per (namespace_id, deduplication_key) - the incident. The conflict target is the filtered unique
-- index, so a resolved row is invisible to it and the next failure opens a fresh incident instead of re-opening
-- the closed one. A keyless raise never conflicts.
ON CONFLICT (namespace_id, deduplication_key) WHERE deduplication_key IS NOT NULL AND resolved_at_utc IS NULL
DO UPDATE SET
    job_id = EXCLUDED.job_id,
    job_ref = EXCLUDED.job_ref,
    alert_severity_code = EXCLUDED.alert_severity_code,
    alert_kind_code = EXCLUDED.alert_kind_code,
    title = EXCLUDED.title,
    alert_message = EXCLUDED.alert_message,
    channel_name = EXCLUDED.channel_name,
    occurrence_count = {{schema}}.alerts.occurrence_count + 1,
    last_projected_execution_number = COALESCE(
        EXCLUDED.last_projected_execution_number,
        {{schema}}.alerts.last_projected_execution_number
    ),
    -- A repeat at a higher severity is sent as a first send is; any other repeat leaves the delivery as it stands.
    delivery_status_code = CASE WHEN EXCLUDED.alert_severity_code > {{schema}}.alerts.alert_severity_code
        THEN EXCLUDED.delivery_status_code ELSE {{schema}}.alerts.delivery_status_code END,
    retry_count = CASE WHEN EXCLUDED.alert_severity_code > {{schema}}.alerts.alert_severity_code THEN 0 ELSE {{schema}}.alerts.retry_count END,
    retry_after_utc = CASE WHEN EXCLUDED.alert_severity_code > {{schema}}.alerts.alert_severity_code THEN NULL ELSE {{schema}}.alerts.retry_after_utc END,
    modified_at_utc = now(),
    version = {{schema}}.alerts.version + 1
WHERE
    @p_source_execution_number::BIGINT IS NULL
    OR {{schema}}.alerts.last_projected_execution_number IS NULL
    OR @p_source_execution_number > {{schema}}.alerts.last_projected_execution_number;

/* The identity's open row, else its newest by stamp and then by mark, which only grows, is the incident the
   raise wrote or the one a guard held the write back on, so its count and mark let the caller re-assert only the
   escalation this event earned. */
/* Read back rather than RETURNed. A keyless raise reads the row it just minted. */
SELECT a.occurrence_count, a.last_projected_execution_number, a.alert_ref
FROM {{schema}}.alerts a
WHERE
    (@p_deduplication_key::VARCHAR IS NULL AND a.alert_ref = @p_alert_ref)
    OR (
        @p_deduplication_key::VARCHAR IS NOT NULL
        AND a.alert_id = (
            SELECT b.alert_id
            FROM {{schema}}.alerts b
            WHERE
                b.namespace_id = (SELECT n.namespace_id FROM {{schema}}.namespaces n WHERE n.namespace_name = @p_namespace_name)
                AND b.deduplication_key = @p_deduplication_key
            ORDER BY
                (b.resolved_at_utc IS NULL) DESC,
                b.created_at_utc DESC,
                b.last_projected_execution_number DESC NULLS LAST,
                b.alert_id DESC
            LIMIT 1
        )
    );
