/* Joined from the refs, so each one seeks ux_jobs_ref; a ref no job holds is absent. */
/* A CROSS JOIN keeps the refs the outer loop, which SQLite never reorders. */
SELECT j.job_ref, j.job_id, j.parent_job_id, ns.namespace_name AS job_namespace, jd.definition_name AS job_name
FROM json_each(@p_job_refs) r
CROSS JOIN {{schema}}.jobs j
INNER JOIN {{schema}}.namespaces ns ON ns.namespace_id = j.namespace_id
INNER JOIN {{schema}}.definitions jd ON jd.definition_id = j.definition_id
WHERE j.job_ref = r.value;
