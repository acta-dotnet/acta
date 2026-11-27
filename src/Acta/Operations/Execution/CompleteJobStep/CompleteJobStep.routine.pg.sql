CREATE OR REPLACE FUNCTION {{schema}}.complete_job_step(
    p_job_id BIGINT,
    p_execution_number BIGINT,
    p_leased_by_worker_id INT4,
    p_step_name VARCHAR,
    p_succeeded BOOLEAN,
    p_result_format_id SMALLINT,
    p_result BYTEA,
    p_failure_message VARCHAR,
    p_version BIGINT
)
RETURNS TABLE (
    outcome_code SMALLINT
)
LANGUAGE plpgsql
AS $$
DECLARE
    v_now TIMESTAMPTZ := now();
    v_executing INT4;
    v_updated INT4;
BEGIN
    -- The step changes only while this attempt holds the job's row, share-locked to commit before the step row
    -- (docs/sql-internals.md, "Execution fence").
    SELECT 1 INTO v_executing
    FROM {{schema}}.jobs_state r
    WHERE
        r.job_id = p_job_id
        AND r.job_status_code = 50 /* JobStatusCode.Executing */
        AND r.execution_number = p_execution_number
        AND r.leased_by_worker_id IS NOT DISTINCT FROM p_leased_by_worker_id
    FOR SHARE;

    IF v_executing IS NULL THEN
        RAISE EXCEPTION 'ACTA:EXECUTION_FENCED:complete_job_step: job % is no longer executing attempt %.', p_job_id, p_execution_number
            USING ERRCODE = 'P0001';
    END IF;

    -- Only an at-most-once body records a failure, and the failure ends the step Failed.
    UPDATE {{schema}}.steps a
    SET
        step_status_code = CASE WHEN p_succeeded THEN 100 /* StepStatusCode.Succeeded */ ELSE 200 /* StepStatusCode.Failed */ END,
        result_format_id = p_result_format_id,
        result = p_result,
        failure_message = p_failure_message,
        recorded_execution_number = p_execution_number,
        modified_at_utc = v_now,
        version = a.version + 1
    WHERE a.job_id = p_job_id AND a.step_name = p_step_name AND a.version = p_version
    RETURNING 1 INTO v_updated;

    RETURN QUERY SELECT CASE
        WHEN v_updated IS NULL THEN 4 /* CompleteJobStepOutcomeCode.StaleVersion */
        WHEN p_succeeded THEN 1 /* CompleteJobStepOutcomeCode.Succeeded */
        ELSE 3 /* CompleteJobStepOutcomeCode.Failed */
    END::SMALLINT;
END;
$$;
