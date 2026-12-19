-- The step changes only while this attempt holds the job's row (docs/sql-internals.md, "Execution fence").
SELECT ACTA_ERROR('ACTA:EXECUTION_FENCED:record_job_step: the job is no longer executing this attempt.')
WHERE NOT EXISTS (
    SELECT 1
    FROM {{schema}}.jobs_state r
    WHERE
        r.job_id = @p_job_id
        AND r.job_status_code = 50 /* JobStatus.Executing */
        AND r.execution_number = @p_execution_number
        AND r.leased_by_worker_id = @p_leased_by_worker_id
);

/* SQLite stores either outcome in one statement, so CHANGES() below counts it, and updates a started step's row
   at the version its start answered. */
/* An ordinary step has no start row, and this one write stores its success: only while no row holds the name,
   and while the job's reset count is the one the body began under. */
/* Only an at-most-once body records a failure, and the failure ends the step Failed. The reset count is checked
   here too: a reset removes the row, and a later start of the name makes another at the same version. */
INSERT INTO {{schema}}.steps (
    job_id, step_name, step_status_code,
    result_format_id, result, failure_message, started_execution_number, recorded_execution_number,
    created_at_utc, modified_at_utc, version
)
SELECT
    @p_job_id, @p_step_name,
    CASE WHEN @p_succeeded THEN 100 /* StepStatus.Succeeded */ ELSE 200 /* StepStatus.Failed */ END,
    @p_result_format_id, @p_result, @p_failure_message, NULL, @p_execution_number,
    {{now}}, {{now}}, 0
WHERE
    @p_reset_count = COALESCE((
        SELECT c.version
        FROM {{schema}}.checkpoints c
        WHERE
            c.job_id = @p_job_id
            AND c.checkpoint_kind_code = 70 /* CheckpointKind.Reset */
            AND c.checkpoint_name = 'sys.reset'
    ), 0)
    AND (
        @p_version IS NULL
        OR EXISTS (
            SELECT 1
            FROM {{schema}}.steps s
            WHERE s.job_id = @p_job_id AND s.step_name = @p_step_name AND s.version = @p_version
        )
    )
ON CONFLICT (job_id, step_name) DO UPDATE SET
    step_status_code = excluded.step_status_code,
    result_format_id = excluded.result_format_id,
    result = excluded.result,
    failure_message = excluded.failure_message,
    recorded_execution_number = excluded.recorded_execution_number,
    modified_at_utc = {{now}},
    version = {{schema}}_steps.version + 1
WHERE {{schema}}_steps.version = @p_version;

SELECT
    CASE
        WHEN CHANGES() = 0 THEN 4 /* RecordJobStepOutcomeCode.StaleVersion */
        WHEN @p_succeeded THEN 1 /* RecordJobStepOutcomeCode.Succeeded */
        ELSE 3 /* RecordJobStepOutcomeCode.Failed */
    END AS outcome_code;
