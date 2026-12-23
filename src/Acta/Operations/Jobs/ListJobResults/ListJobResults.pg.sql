/* Joined from the executions, so each one seeks pk_jobs_state. An execution the job has left, or that stored no result
   or one over the limit, is absent. The job's namespace and name come with each result, for the result type check. */
/* Each probe is a LATERAL subquery that OFFSET 0 keeps from becoming a join: a plan built while the tables were small
   would hash all of jobs_state. */
SELECT
    x.job_id,
    x.job_namespace,
    x.job_name,
    x.result_format_id,
    x.result
FROM json_to_recordset(@p_executions::json) AS e (job_id BIGINT, execution_number BIGINT)
CROSS JOIN LATERAL (
    SELECT
        r.job_id,
        ns.namespace_name AS job_namespace,
        jd.definition_name AS job_name,
        r.result_format_id,
        r.result
    FROM {{schema}}.jobs_state r
    INNER JOIN {{schema}}.jobs j ON j.job_id = r.job_id
    INNER JOIN {{schema}}.namespaces ns ON ns.namespace_id = j.namespace_id
    INNER JOIN {{schema}}.definitions jd ON jd.definition_id = j.definition_id
    WHERE
        r.job_id = e.job_id
        AND r.execution_number = e.execution_number
        AND r.result_format_id <> 0 /* JobPayloadFormat.None */
        AND octet_length(r.result) <= @p_max_result_bytes
    OFFSET 0
) x;
