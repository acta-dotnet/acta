CREATE OR REPLACE FUNCTION {{schema}}.start_job_step(
    p_job_id BIGINT,
    p_execution_number BIGINT,
    p_leased_by_worker_id INT4,
    p_step_name VARCHAR,
    p_at_most_once BOOLEAN
)
RETURNS TABLE (
    outcome_code SMALLINT,
    version BIGINT,
    result_format_id SMALLINT,
    result BYTEA,
    failure_message VARCHAR,
    started_execution_number BIGINT
)
LANGUAGE plpgsql
AS $$
DECLARE
    v_now TIMESTAMPTZ := now();
    v_executing INT4;
    v_state SMALLINT;
    v_version BIGINT;
    v_rfid SMALLINT;
    v_result BYTEA;
    v_rmsg VARCHAR;
    v_started BIGINT;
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
        RAISE EXCEPTION 'ACTA:EXECUTION_FENCED:start_job_step: job % is no longer executing attempt %.', p_job_id, p_execution_number
            USING ERRCODE = 'P0001';
    END IF;

    SELECT
        a.step_status_code,
        a.version AS step_version,
        a.result_format_id AS step_result_format_id,
        a.result AS step_result,
        a.failure_message AS step_failure_message,
        a.started_execution_number AS step_started_execution_number
    INTO v_state, v_version, v_rfid, v_result, v_rmsg, v_started
    FROM {{schema}}.steps a
    WHERE
        a.job_id = p_job_id
        AND a.step_name = p_step_name
    FOR UPDATE;

    IF v_state IS NULL THEN
        INSERT INTO {{schema}}.steps (
            job_id,
            step_name,
            step_status_code,
            result_format_id,
            started_execution_number,
            recorded_execution_number,
            created_at_utc,
            modified_at_utc,
            version)
        VALUES (
            p_job_id,
            p_step_name,
            10 /* StepStatus.Pending */,
            0 /* JobPayloadFormat.None */,
            p_execution_number,
            NULL,
            v_now,
            v_now,
            0)
        ON CONFLICT (job_id, step_name) DO NOTHING
        RETURNING steps.version AS inserted_step_version
        INTO v_version;

        IF v_version IS NOT NULL THEN
            RETURN QUERY SELECT 1 /* StartJobStepOutcomeCode.Invoke */::SMALLINT, v_version,
                0 /* JobPayloadFormat.None */::SMALLINT, NULL::BYTEA, NULL::VARCHAR, p_execution_number;
            RETURN;
        END IF;

        -- A share lock on the job's row lets two starts of one step run at once, so another start can have inserted the
        -- step first: read it as a replay would.
        SELECT
            a.step_status_code,
            a.version AS step_version,
            a.result_format_id AS step_result_format_id,
            a.result AS step_result,
            a.failure_message AS step_failure_message,
            a.started_execution_number AS step_started_execution_number
        INTO v_state, v_version, v_rfid, v_result, v_rmsg, v_started
        FROM {{schema}}.steps a
        WHERE
            a.job_id = p_job_id
            AND a.step_name = p_step_name
        FOR UPDATE;
    END IF;

    IF v_state = 100 /* StepStatus.Succeeded */ THEN

        RETURN QUERY SELECT 3 /* StartJobStepOutcomeCode.ReplaySuccess */::SMALLINT, v_version,
            v_rfid, v_result, NULL::VARCHAR, v_started;
    ELSIF v_state = 200 /* StepStatus.Failed */ THEN

        RETURN QUERY SELECT 4 /* StartJobStepOutcomeCode.Failed */::SMALLINT, v_version,
            0 /* JobPayloadFormat.None */::SMALLINT, NULL::BYTEA, v_rmsg, v_started;
    ELSIF v_state = 230 /* StepStatus.Interrupted */ THEN
        -- Terminal at-most-once ambiguity from an earlier replay; re-throw consistently, no mutation.
        RETURN QUERY SELECT 5 /* StartJobStepOutcomeCode.Interrupted */::SMALLINT, v_version,
            0 /* JobPayloadFormat.None */::SMALLINT, NULL::BYTEA, NULL::VARCHAR, v_started;
    ELSIF p_at_most_once THEN
        -- Pending step re-entered on replay under AtMostOnce: the worker died after start_job_step recorded the pending
        -- row but before record_job_step. Do not re-invoke; terminalize the row Interrupted (one transition, one version
        -- bump) and let the orchestration throw StepInterruptedException.
        UPDATE {{schema}}.steps a
        SET
            step_status_code = 230 /* StepStatus.Interrupted */,
            failure_message = 'At-most-once step re-entered before completion; outcome unknown.',
            recorded_execution_number = p_execution_number,
            modified_at_utc = v_now,
            version = a.version + 1
        WHERE
            a.job_id = p_job_id
            AND a.step_name = p_step_name
        RETURNING a.version AS interrupted_step_version INTO v_version;

        RETURN QUERY SELECT 5 /* StartJobStepOutcomeCode.Interrupted */::SMALLINT, v_version,
            0 /* JobPayloadFormat.None */::SMALLINT, NULL::BYTEA, NULL::VARCHAR, v_started;
    ELSE
        -- An ordinary step with no success recorded runs again, its row unchanged.
        RETURN QUERY SELECT 2 /* StartJobStepOutcomeCode.InvokeAgain */::SMALLINT, v_version,
            0 /* JobPayloadFormat.None */::SMALLINT, NULL::BYTEA, NULL::VARCHAR, v_started;
    END IF;
END;
$$;
