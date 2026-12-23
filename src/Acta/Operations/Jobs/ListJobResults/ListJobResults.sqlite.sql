/* Joined from the executions, so each one seeks pk_jobs_state. An execution the job has left, or that stored no result
   or one over the limit, is absent. The job's namespace and name come with each result, for the result type check. */
/* A CROSS JOIN keeps the executions the outer loop, which SQLite never reorders. */
SELECT
    r.job_id,
    ns.namespace_name AS job_namespace,
    jd.definition_name AS job_name,
    r.result_format_id,
    r.result
FROM json_each(@p_executions) e
CROSS JOIN {{schema}}.jobs_state r
INNER JOIN {{schema}}.jobs j ON j.job_id = r.job_id
INNER JOIN {{schema}}.namespaces ns ON ns.namespace_id = j.namespace_id
INNER JOIN {{schema}}.definitions jd ON jd.definition_id = j.definition_id
WHERE
    r.job_id = json_extract(e.value, '$.job_id')
    AND r.execution_number = json_extract(e.value, '$.execution_number')
    AND r.result_format_id <> 0 /* JobPayloadFormat.None */
    AND length(r.result) <= @p_max_result_bytes;
