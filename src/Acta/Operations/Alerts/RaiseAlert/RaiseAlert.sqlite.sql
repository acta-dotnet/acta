-- An unknown namespace or job, or a superseded execution fence, is refused before anything is written.
SELECT ACTA_ERROR('raise_alert: unknown namespace')
WHERE NOT EXISTS (SELECT 1 FROM {{schema}}.namespaces n WHERE n.namespace_name = @p_namespace_name);

SELECT ACTA_ERROR('ACTA:EXECUTION_FENCED:raise_alert: the job is no longer executing this attempt.')
WHERE
    @p_execution_number IS NOT NULL
    AND NOT EXISTS (
        SELECT 1
        FROM {{schema}}.jobs_state r
        WHERE
            r.job_id = @p_job_id
            AND r.job_status_code = 50 /* JobStatus.Executing */
            AND r.execution_number = @p_execution_number
            AND r.leased_by_worker_id = @p_leased_by_worker_id
    );

-- Its own leading statement (the EnqueueJob guard-stack shape), because the insert below is filtered
-- by the ghost guard: a raise whose row that guard removes never evaluates its SELECT list, so an
-- unknown job would pass silently where the other two dialects reject it before any guard runs.
SELECT ACTA_ERROR('ACTA:ALERT_UNKNOWN_JOB:raise_alert: unknown job id')
WHERE
    @p_job_id IS NOT NULL
    AND NOT EXISTS (SELECT 1 FROM {{schema}}.jobs j WHERE j.job_id = @p_job_id);

INSERT INTO {{schema}}.alerts (
    namespace_id, alert_ref, job_id, job_ref,
    alert_severity_code, alert_kind_code, title, alert_message, channel_name,
    deduplication_key, occurrence_count, last_projected_execution_number,
    delivery_status_code, retry_count, created_at_utc, modified_at_utc, version
)
SELECT
    ns.namespace_id,
    @p_alert_ref,
    @p_job_id,
    jr.job_ref,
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
    {{now}},
    {{now}},
    0
FROM {{schema}}.namespaces ns
LEFT JOIN {{schema}}.jobs jr ON jr.job_id = @p_job_id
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
    job_id = excluded.job_id,
    job_ref = excluded.job_ref,
    alert_severity_code = excluded.alert_severity_code,
    alert_kind_code = excluded.alert_kind_code,
    title = excluded.title,
    alert_message = excluded.alert_message,
    channel_name = excluded.channel_name,
    occurrence_count = {{schema}}.alerts.occurrence_count + 1,
    last_projected_execution_number = COALESCE(
        excluded.last_projected_execution_number,
        {{schema}}.alerts.last_projected_execution_number
    ),
    -- A repeat at a higher severity is sent as a first send is; any other repeat leaves the delivery as it stands.
    delivery_status_code = CASE WHEN excluded.alert_severity_code > {{schema}}.alerts.alert_severity_code
        THEN excluded.delivery_status_code ELSE {{schema}}.alerts.delivery_status_code END,
    retry_count = CASE WHEN excluded.alert_severity_code > {{schema}}.alerts.alert_severity_code THEN 0 ELSE {{schema}}.alerts.retry_count END,
    retry_after_utc = CASE WHEN excluded.alert_severity_code > {{schema}}.alerts.alert_severity_code THEN NULL ELSE {{schema}}.alerts.retry_after_utc END,
    modified_at_utc = {{now}},
    version = {{schema}}.alerts.version + 1
WHERE
    @p_source_execution_number IS NULL
    OR {{schema}}.alerts.last_projected_execution_number IS NULL
    OR @p_source_execution_number > {{schema}}.alerts.last_projected_execution_number;

-- Read back rather than RETURNed, and unconditionally: SQLite has no procedural branch and the caller
-- takes this file's LAST result set, so a read producing rows only when the write was held back would
-- leave the applied path with nothing to return. The two arms below are mutually exclusive.
SELECT a.occurrence_count, a.last_projected_execution_number, a.alert_ref
FROM {{schema}}.alerts a
WHERE
    (@p_deduplication_key IS NULL AND a.alert_ref = @p_alert_ref) -- keyless: the row just minted
    OR (
        @p_deduplication_key IS NOT NULL
        /* The identity's open row, else its newest by stamp and then by mark, which only grows, is the incident the
           raise wrote or the one a guard held the write back on, so its count and mark let the caller re-assert only the
           escalation this event earned. */
        /* The order sits inside the subquery, which seeks one identity's few rows, because a top-level OR is served by a
           multi-index union that cannot also satisfy an ORDER BY. */
        AND a.alert_id = (
            SELECT b.alert_id
            FROM {{schema}}.alerts b
            WHERE
                b.namespace_id = (SELECT ns.namespace_id FROM {{schema}}.namespaces ns WHERE ns.namespace_name = @p_namespace_name)
                AND b.deduplication_key = @p_deduplication_key
            ORDER BY
                (b.resolved_at_utc IS NULL) DESC,
                b.created_at_utc DESC,
                b.last_projected_execution_number DESC,
                b.alert_id DESC
            LIMIT 1
        )
    );
