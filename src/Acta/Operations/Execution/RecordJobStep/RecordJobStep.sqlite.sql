-- The step changes only while this attempt holds the job's row (docs/sql-internals.md, "Execution fence").
SELECT ACTA_ERROR('ACTA:EXECUTION_FENCED:record_job_step: the job is no longer executing this attempt.')
WHERE NOT EXISTS (
    SELECT 1
    FROM {{schema}}.jobs_state r
    WHERE
        r.job_id = @p_job_id
        AND r.job_status_code = 50 /* JobStatusCode.Executing */
        AND r.execution_number = @p_execution_number
        AND r.leased_by_worker_id = @p_leased_by_worker_id
);

-- One statement stores the outcome, so CHANGES() below counts it, only while the job's reset count is the one the body
-- began under. A step with no start has no version: its success is inserted while no row holds the name. A started
-- step's row is updated at the version its start answered; only an at-most-once body records a failure.
INSERT INTO {{schema}}.steps (
    job_id, step_name, step_status_code,
    result_format_id, result, failure_message, started_execution_number, recorded_execution_number
)
SELECT
    @p_job_id, @p_step_name,
    CASE WHEN @p_succeeded THEN 100 /* StepStatusCode.Succeeded */ ELSE 200 /* StepStatusCode.Failed */ END,
    @p_result_format_id, @p_result, @p_failure_message, NULL, @p_execution_number
WHERE
    @p_reset_count = COALESCE((
        SELECT c.version
        FROM {{schema}}.checkpoints c
        WHERE
            c.job_id = @p_job_id
            AND c.checkpoint_kind_code = 70 /* CheckpointKindCode.Reset */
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
