CREATE OR REPLACE FUNCTION {{schema}}.access_job_checkpoint(
    p_action SMALLINT,
    p_job_id BIGINT,
    p_execution_number BIGINT,
    p_leased_by_worker_id INT4,
    p_checkpoint_kind_code SMALLINT,
    p_checkpoint_name VARCHAR,
    p_value_format_id SMALLINT,
    p_value BYTEA
)
RETURNS TABLE (found INT4, value_format_id SMALLINT, value BYTEA, version BIGINT)
LANGUAGE plpgsql
AS $$
DECLARE
    v_executing INT4;
    v_stored INT4;
    v_value_format_id SMALLINT;
    v_value BYTEA;
    v_version BIGINT;
    v_deleted INT4;
BEGIN
    IF p_action IN (10 /* AccessJobCheckpointAction.Set */, 30 /* AccessJobCheckpointAction.GetOrSet */)
       AND (p_value_format_id = 0 /* JobPayloadFormat.None */ OR p_value IS NULL) THEN
        RAISE EXCEPTION 'Variable payload must use a non-zero format id and non-NULL value.';
    END IF;

    /* A write lands only while this attempt holds the job's row (docs/sql-internals.md, "Execution fence"). */
    /* PostgreSQL share-locks that row to the commit. Reads take no lock. */
    IF p_action IN (10 /* AccessJobCheckpointAction.Set */, 30 /* AccessJobCheckpointAction.GetOrSet */, 50 /* AccessJobCheckpointAction.Delete */) THEN
        SELECT 1 INTO v_executing
        FROM {{schema}}.jobs_state r
        WHERE
            r.job_id = p_job_id
            AND r.job_status_code = 50 /* JobStatus.Executing */
            AND r.execution_number = p_execution_number
            AND r.leased_by_worker_id IS NOT DISTINCT FROM p_leased_by_worker_id
        FOR SHARE;

        IF v_executing IS NULL THEN
            RAISE EXCEPTION 'ACTA:EXECUTION_FENCED:access_job_checkpoint: job % is no longer executing attempt %.', p_job_id, p_execution_number
                USING ERRCODE = 'P0001';
        END IF;
    END IF;

    IF p_action = 10 /* AccessJobCheckpointAction.Set */ THEN
        INSERT INTO {{schema}}.checkpoints (
            job_id,
            checkpoint_kind_code,
            checkpoint_name,
            value_format_id,
            value,
            execution_number,
            created_at_utc,
            modified_at_utc,
            version)
        VALUES (
            p_job_id,
            p_checkpoint_kind_code,
            p_checkpoint_name,
            p_value_format_id,
            p_value,
            p_execution_number,
            now(),
            now(),
            0)
        ON CONFLICT (job_id, checkpoint_kind_code, checkpoint_name) DO UPDATE SET
            value_format_id = EXCLUDED.value_format_id,
            value = EXCLUDED.value,
            execution_number = EXCLUDED.execution_number,
            modified_at_utc = now(),
            version = {{schema}}.checkpoints.version + 1;

        RETURN QUERY SELECT 1::INT4, NULL::SMALLINT, NULL::BYTEA, NULL::BIGINT;
    ELSIF p_action = 20 /* AccessJobCheckpointAction.Get */ THEN
        SELECT 1, jv.value_format_id AS stored_value_format_id, jv.value AS stored_value, jv.version AS stored_version
        INTO v_stored, v_value_format_id, v_value, v_version
        FROM {{schema}}.checkpoints AS jv
        WHERE
            jv.job_id = p_job_id
            AND jv.checkpoint_kind_code = p_checkpoint_kind_code
            AND jv.checkpoint_name = p_checkpoint_name;

        RETURN QUERY SELECT CASE WHEN v_stored IS NULL THEN 0 ELSE 1 END::INT4, v_value_format_id, v_value, v_version;
    ELSIF p_action = 30 /* AccessJobCheckpointAction.GetOrSet */ THEN
        LOOP
            SELECT 1, jv.value_format_id AS stored_value_format_id, jv.value AS stored_value, jv.version AS stored_version
            INTO v_stored, v_value_format_id, v_value, v_version
            FROM {{schema}}.checkpoints AS jv
            WHERE
                jv.job_id = p_job_id
                AND jv.checkpoint_kind_code = p_checkpoint_kind_code
                AND jv.checkpoint_name = p_checkpoint_name;

            EXIT WHEN v_stored IS NOT NULL;

            INSERT INTO {{schema}}.checkpoints AS inserted (
                job_id,
                checkpoint_kind_code,
                checkpoint_name,
                value_format_id,
                value,
                execution_number,
                created_at_utc,
                modified_at_utc,
                version)
            VALUES (
                p_job_id,
                p_checkpoint_kind_code,
                p_checkpoint_name,
                p_value_format_id,
                p_value,
                p_execution_number,
                now(),
                now(),
                0)
            ON CONFLICT (job_id, checkpoint_kind_code, checkpoint_name) DO NOTHING
            RETURNING 1, inserted.value_format_id AS stored_value_format_id, inserted.value AS stored_value, inserted.version AS stored_version
            INTO v_stored, v_value_format_id, v_value, v_version;

            EXIT WHEN v_stored IS NOT NULL;
        END LOOP;

        RETURN QUERY SELECT 1::INT4, v_value_format_id, v_value, v_version;
    ELSIF p_action = 40 /* AccessJobCheckpointAction.Exists */ THEN
        RETURN QUERY
        SELECT CASE WHEN EXISTS (
            SELECT 1
            FROM {{schema}}.checkpoints AS jv
            WHERE
                jv.job_id = p_job_id
                AND jv.checkpoint_kind_code = p_checkpoint_kind_code
                AND jv.checkpoint_name = p_checkpoint_name
        ) THEN 1 ELSE 0 END::INT4, NULL::SMALLINT, NULL::BYTEA, NULL::BIGINT;
    ELSIF p_action = 50 /* AccessJobCheckpointAction.Delete */ THEN
        DELETE FROM {{schema}}.checkpoints AS jv
        WHERE
            jv.job_id = p_job_id
            AND jv.checkpoint_kind_code = p_checkpoint_kind_code
            AND jv.checkpoint_name = p_checkpoint_name
        RETURNING 1 INTO v_deleted;

        RETURN QUERY SELECT CASE WHEN v_deleted IS NULL THEN 0 ELSE 1 END::INT4, NULL::SMALLINT, NULL::BYTEA, NULL::BIGINT;
    ELSE
        RAISE EXCEPTION 'access_job_checkpoint received an unknown action.';
    END IF;
END;
$$;
