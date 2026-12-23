/* Joined from the executions, so each one seeks pk_jobs_state. An execution the job has left, or that stored no result
   or one over the limit, is absent. The job's namespace and name come with each result, for the result type check. */
/* The join order and every seek are forced: a join by key scans a small table until it is told to, and with
   READ_COMMITTED_SNAPSHOT off that scan waits on rows other namespaces hold. */
SELECT
    r.job_id,
    ns.namespace_name AS job_namespace,
    jd.definition_name AS job_name,
    r.result_format_id,
    r.result
FROM OPENJSON (@p_executions) WITH (job_id BIGINT '$.job_id', execution_number BIGINT '$.execution_number') AS e
INNER JOIN {{schema}}.jobs_state r WITH (FORCESEEK) ON r.job_id = e.job_id AND r.execution_number = e.execution_number
INNER JOIN {{schema}}.jobs j WITH (FORCESEEK) ON j.job_id = r.job_id
INNER JOIN {{schema}}.namespaces ns WITH (FORCESEEK) ON ns.namespace_id = j.namespace_id
INNER JOIN {{schema}}.definitions jd WITH (FORCESEEK) ON jd.definition_id = j.definition_id
WHERE
    r.result_format_id <> 0 /* JobPayloadFormat.None */
    AND DATALENGTH(r.result) <= @p_max_result_bytes
OPTION (FORCE ORDER, LOOP JOIN);
