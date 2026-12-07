CREATE OR REPLACE FUNCTION {{schema}}.arm_or_consume_job_sleep_timer(
    p_job_id BIGINT,
    p_execution_number BIGINT,
    p_leased_by_worker_id INT4,
    p_checkpoint_name VARCHAR,
    p_delay_seconds INT4 DEFAULT NULL,
    p_resume_at_utc TIMESTAMPTZ DEFAULT NULL
)
RETURNS TABLE (
    outcome_code SMALLINT,
    due_at_utc TIMESTAMPTZ
)
LANGUAGE plpgsql
AS $$
DECLARE
    v_now TIMESTAMPTZ := now();
    v_due TIMESTAMPTZ := COALESCE(p_resume_at_utc, now() + p_delay_seconds * INTERVAL '1 second');
    v_executing INT4;
    v_state SMALLINT;
    v_existing_due TIMESTAMPTZ;
BEGIN
    -- The job's row is the timer's job-level mutex, and the execution fence: the timer changes only while this attempt
    -- holds it (docs/sql-internals.md, "Execution fence").
    SELECT 1 INTO v_executing
    FROM {{schema}}.jobs_state r0
    WHERE
        r0.job_id = p_job_id
        AND r0.job_status_code = 50 /* JobStatusCode.Executing */
        AND r0.execution_number = p_execution_number
        AND r0.leased_by_worker_id IS NOT DISTINCT FROM p_leased_by_worker_id
    FOR UPDATE;

    IF v_executing IS NULL THEN
        RAISE EXCEPTION 'ACTA:EXECUTION_FENCED:arm_or_consume_job_sleep_timer: job % is no longer executing attempt %.', p_job_id, p_execution_number
            USING ERRCODE = 'P0001';
    END IF;

    SELECT jt.checkpoint_status_code, jt.due_at_utc AS existing_due_at_utc INTO v_state, v_existing_due
    FROM {{schema}}.checkpoints jt
    WHERE
        jt.job_id = p_job_id
        AND jt.checkpoint_kind_code = 30 /* CheckpointKindCode.Timer */
        AND jt.checkpoint_name = p_checkpoint_name;

    IF v_state = 10 /* CheckpointStatusCode.Pending */ AND v_existing_due > v_now THEN

        RETURN QUERY SELECT 1 /* ArmOrConsumeJobSleepTimerOutcomeCode.Suspend */::SMALLINT, v_existing_due;
    ELSIF v_state = 10 /* CheckpointStatusCode.Pending */ THEN

        UPDATE {{schema}}.checkpoints jt
        SET
            checkpoint_status_code = 120 /* CheckpointStatusCode.Consumed */,
            execution_number = p_execution_number,
            modified_at_utc = now(),
            version = jt.version + 1
        WHERE
            jt.job_id = p_job_id
            AND jt.checkpoint_kind_code = 30 /* CheckpointKindCode.Timer */
            AND jt.checkpoint_name = p_checkpoint_name;
        /* Only the worker still executing may clear the instant. A reclaimed row is Ready again on an
           instant the reclaim owns, and ck_jobs_state_ready_due requires a Ready row to keep one. */
        UPDATE {{schema}}.jobs_state r2
        SET
            next_run_at_utc = NULL,
            modified_at_utc = now(),
            version = r2.version + 1
        WHERE
            r2.job_id = p_job_id
            AND r2.job_status_code = 50 /* JobStatusCode.Executing */;
        RETURN QUERY SELECT 2 /* ArmOrConsumeJobSleepTimerOutcomeCode.Continue */::SMALLINT, NULL::TIMESTAMPTZ;
    ELSIF v_state IS NOT NULL THEN

        RETURN QUERY SELECT 2 /* ArmOrConsumeJobSleepTimerOutcomeCode.Continue */::SMALLINT, NULL::TIMESTAMPTZ;
    ELSIF v_due <= v_now THEN

        RETURN QUERY SELECT 2 /* ArmOrConsumeJobSleepTimerOutcomeCode.Continue */::SMALLINT, NULL::TIMESTAMPTZ;
    ELSIF EXISTS (SELECT 1 FROM {{schema}}.checkpoints jt WHERE jt.job_id = p_job_id AND jt.checkpoint_kind_code = 30 /* CheckpointKindCode.Timer */ AND jt.checkpoint_status_code = 10 /* CheckpointStatusCode.Pending */) THEN
        RETURN QUERY SELECT 3 /* ArmOrConsumeJobSleepTimerOutcomeCode.Reject */::SMALLINT, NULL::TIMESTAMPTZ;
    ELSE
        -- CockroachDB needs a write-back on the locked job row to refresh waiting snapshots; PostgreSQL and YugabyteDB
        -- read each statement afresh without leaving a dead tuple on jobs_state.
        IF current_setting('crdb_version', true) IS NOT NULL THEN
            UPDATE {{schema}}.jobs_state r1
            SET failure_count = r1.failure_count
            WHERE r1.job_id = p_job_id;
        END IF;
        INSERT INTO {{schema}}.checkpoints (
            job_id,
            checkpoint_kind_code,
            checkpoint_name,
            checkpoint_status_code,
            due_at_utc,
            execution_number,
            created_at_utc,
            modified_at_utc,
            version)
        VALUES (
            p_job_id,
            30 /* CheckpointKindCode.Timer */,
            p_checkpoint_name,
            10 /* CheckpointStatusCode.Pending */,
            v_due,
            p_execution_number,
            now(),
            now(),
            0);
        RETURN QUERY SELECT 1 /* ArmOrConsumeJobSleepTimerOutcomeCode.Suspend */::SMALLINT, v_due;
    END IF;
END;
$$;
