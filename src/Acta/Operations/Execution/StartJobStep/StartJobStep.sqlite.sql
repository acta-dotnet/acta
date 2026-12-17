-- The step changes only while this attempt holds the job's row (docs/sql-internals.md, "Execution fence").
SELECT ACTA_ERROR('ACTA:EXECUTION_FENCED:start_job_step: the job is no longer executing this attempt.')
WHERE NOT EXISTS (
    SELECT 1
    FROM {{schema}}.jobs_state r
    WHERE
        r.job_id = @p_job_id
        AND r.job_status_code = 50 /* JobStatus.Executing */
        AND r.execution_number = @p_execution_number
        AND r.leased_by_worker_id = @p_leased_by_worker_id
);

/* Pending step re-entered on replay under AtMostOnce: the worker died after start_job_step recorded the pending
   row but before record_job_step. Do not re-invoke; terminalize the row Interrupted (one transition, one version
   bump) and let the orchestration throw StepInterruptedException. */
/* An ordinary step with no success recorded runs again, its row unchanged. */
UPDATE {{schema}}.steps
SET
    step_status_code = 230 /* StepStatus.Interrupted */,
    failure_message = 'At-most-once step re-entered before completion; outcome unknown.',
    recorded_execution_number = @p_execution_number,
    modified_at_utc = {{now}},
    version = version + 1
WHERE
    @p_at_most_once
    AND job_id = @p_job_id AND step_name = @p_step_name
    AND step_status_code = 10 /* StepStatus.Pending */;

INSERT INTO {{schema}}.steps (
    job_id, step_name, step_status_code,
    result_format_id, started_execution_number, recorded_execution_number,
    created_at_utc, modified_at_utc, version
)
SELECT
    @p_job_id,
    @p_step_name,
    10 /* StepStatus.Pending */,
    0 /* JobPayloadFormat.None */,
    @p_execution_number,
    NULL,
    {{now}},
    {{now}},
    0
WHERE NOT EXISTS (
    SELECT 1 FROM {{schema}}.steps a
    WHERE a.job_id = @p_job_id AND a.step_name = @p_step_name
);

-- changes() counts the rows of the INSERT just above, the last write statement: 1 when this call opened the
-- step.
SELECT
    CASE
        WHEN a.step_status_code = 100 /* StepStatus.Succeeded */ THEN 3 /* StartJobStepOutcomeCode.ReplaySuccess */
        WHEN a.step_status_code = 200 /* StepStatus.Failed */ THEN 4 /* StartJobStepOutcomeCode.Failed */
        WHEN a.step_status_code = 230 /* StepStatus.Interrupted */ THEN 5 /* StartJobStepOutcomeCode.Interrupted */
        ELSE CASE WHEN changes() = 1 THEN 1 /* StartJobStepOutcomeCode.Invoke */ ELSE 2 /* StartJobStepOutcomeCode.InvokeAgain */ END
    END AS outcome_code,
    a.version AS version,
    CASE
        WHEN a.step_status_code = 100 /* StepStatus.Succeeded */
            THEN a.result_format_id
        ELSE 0 /* JobPayloadFormat.None */
    END AS result_format_id,
    CASE WHEN a.step_status_code = 100 /* StepStatus.Succeeded */ THEN a.result ELSE NULL END AS result,
    CASE WHEN a.step_status_code = 200 /* StepStatus.Failed */ THEN a.failure_message ELSE NULL END AS failure_message,
    a.started_execution_number
FROM {{schema}}.steps a
WHERE a.job_id = @p_job_id AND a.step_name = @p_step_name;
