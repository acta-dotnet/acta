CREATE OR REPLACE FUNCTION {{schema}}.record_job_step(
    p_job_id BIGINT,
    p_execution_number BIGINT,
    p_leased_by_worker_id INT4,
    p_step_name VARCHAR,
    p_succeeded BOOLEAN,
    p_result_format_id SMALLINT,
    p_result BYTEA,
    p_failure_message VARCHAR,
    p_version BIGINT,
    p_reset_count BIGINT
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
    /* The step changes only while this attempt holds the job's row (docs/sql-internals.md, "Execution fence"). */
    /* PostgreSQL share-locks that row to the commit, before the step row. */
    SELECT 1 INTO v_executing
    FROM {{schema}}.jobs_state r
    WHERE
        r.job_id = p_job_id
        AND r.job_status_code = 50 /* JobStatus.Executing */
        AND r.execution_number = p_execution_number
        AND r.leased_by_worker_id IS NOT DISTINCT FROM p_leased_by_worker_id
    FOR SHARE;

    IF v_executing IS NULL THEN
        RAISE EXCEPTION 'ACTA:EXECUTION_FENCED:record_job_step: job % is no longer executing attempt %.', p_job_id, p_execution_number
            USING ERRCODE = 'P0001';
    END IF;

    IF p_version IS NULL THEN
        /* An ordinary step has no start row, and this one write stores its success: only while no row holds the name,
           and while the job's reset count is the one the body began under. */
        /* A reset waits for the lock above, so the count read here stands to the commit. */
        INSERT INTO {{schema}}.steps (
            job_id,
            step_name,
            step_status_code,
            result_format_id,
            result,
            started_execution_number,
            recorded_execution_number,
            created_at_utc,
            modified_at_utc,
            version)
        SELECT
            p_job_id,
            p_step_name,
            100 /* StepStatus.Succeeded */,
            p_result_format_id,
            p_result,
            NULL::BIGINT,
            p_execution_number,
            v_now,
            v_now,
            0
        WHERE p_reset_count = COALESCE((
            SELECT c.version
            FROM {{schema}}.checkpoints c
            WHERE
                c.job_id = p_job_id
                AND c.checkpoint_kind_code = 70 /* CheckpointKind.Reset */
                AND c.checkpoint_name = 'sys.reset'
        ), 0)
        ON CONFLICT (job_id, step_name) DO NOTHING
        RETURNING 1 INTO v_updated;
    ELSE
        -- Only an at-most-once body records a failure, and the failure ends the step Failed. The reset count is checked
        -- here too: a reset removes the row, and a later start of the name makes another at the same version.
        UPDATE {{schema}}.steps a
        SET
            step_status_code = CASE WHEN p_succeeded THEN 100 /* StepStatus.Succeeded */ ELSE 200 /* StepStatus.Failed */ END,
            result_format_id = p_result_format_id,
            result = p_result,
            failure_message = p_failure_message,
            recorded_execution_number = p_execution_number,
            modified_at_utc = v_now,
            version = a.version + 1
        WHERE
            a.job_id = p_job_id
            AND a.step_name = p_step_name
            AND a.version = p_version
            AND p_reset_count = COALESCE((
                SELECT c.version
                FROM {{schema}}.checkpoints c
                WHERE
                    c.job_id = p_job_id
                    AND c.checkpoint_kind_code = 70 /* CheckpointKind.Reset */
                    AND c.checkpoint_name = 'sys.reset'
            ), 0)
        RETURNING 1 INTO v_updated;
    END IF;

    RETURN QUERY SELECT CASE
        WHEN v_updated IS NULL THEN 4 /* RecordJobStepOutcomeCode.StaleVersion */
        WHEN p_succeeded THEN 1 /* RecordJobStepOutcomeCode.Succeeded */
        ELSE 3 /* RecordJobStepOutcomeCode.Failed */
    END::SMALLINT;
END;
$$;
