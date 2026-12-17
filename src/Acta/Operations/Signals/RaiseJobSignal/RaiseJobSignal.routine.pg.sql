CREATE OR REPLACE FUNCTION {{schema}}.raise_job_signal(
    p_job_id BIGINT,
    p_checkpoint_kind_code SMALLINT,
    p_checkpoint_name VARCHAR,
    p_value_format_id SMALLINT,
    p_value BYTEA,
    p_event_message VARCHAR,
    p_actor VARCHAR,
    p_details_format_id SMALLINT,
    p_details BYTEA,
    p_child_job_ref UUID,
    p_child_status SMALLINT
)
RETURNS TABLE (action SMALLINT, status SMALLINT)
LANGUAGE plpgsql
AS $$
DECLARE
    v_now TIMESTAMPTZ := now();
    v_existing SMALLINT;
    v_fmt SMALLINT;
    v_val BYTEA;
    v_due TIMESTAMPTZ;
    v_expired BOOLEAN := FALSE;
    v_message VARCHAR;
    v_landing VARCHAR;
    v_child_ref VARCHAR;
    v_from_status SMALLINT;
    v_namespace_id INT4;
    v_lineage_root_job_id BIGINT;
    v_definition_id INT4;
    v_tenant_id INT4;
    v_execution_number BIGINT;
    v_event_recording SMALLINT;
    v_details BYTEA;
    v_child_status SMALLINT;
    v_locked_count BIGINT;
BEGIN

    -- PostgreSQL raises a child's latch under the child's row and its parent's, in job id order as a landing child
    -- takes them (docs/sql-internals.md, "Locks on several rows"): a restart of the child waits for this raise and
    -- takes its outcome back, or commits first and is read in the next statement. A purged child has no row.
    IF p_child_job_ref IS NOT NULL THEN
        SELECT count(*) INTO v_locked_count
        FROM unnest(ARRAY(
            SELECT x.job_id
            FROM (
                SELECT p_job_id AS job_id
                UNION
                SELECT cj.job_id FROM {{schema}}.jobs cj WHERE cj.job_ref = p_child_job_ref
            ) x
            ORDER BY x.job_id
        )) AS k (job_id)
        CROSS JOIN LATERAL (
            SELECT 1
            FROM {{schema}}.jobs_state r
            WHERE r.job_id = k.job_id
            FOR UPDATE OF r
        ) locked_rows;

        SELECT c.job_status_code INTO v_child_status
        FROM {{schema}}.jobs cj
        INNER JOIN {{schema}}.jobs_state c ON c.job_id = cj.job_id
        WHERE cj.job_ref = p_child_job_ref;
    END IF;

    -- The job's row comes before its checkpoint's in every path, a restart and the retention purge included
    -- (docs/sql-internals.md, "Step, checkpoint and rate locks").
    SELECT
        r.job_status_code,
        j.namespace_id,
        COALESCE(j.lineage_root_job_id, j.job_id),
        j.definition_id,
        j.tenant_id,
        r.execution_number,
        j.event_recording_code
    INTO v_from_status, v_namespace_id, v_lineage_root_job_id, v_definition_id, v_tenant_id, v_execution_number, v_event_recording
    FROM {{schema}}.jobs_state r
    JOIN {{schema}}.jobs j ON j.job_id = r.job_id
    WHERE r.job_id = p_job_id
    FOR UPDATE OF r;

    IF v_from_status IS NULL THEN
        RETURN QUERY SELECT 2 /* ControlAction.NotFound */::SMALLINT, NULL::SMALLINT;
        RETURN;
    END IF;

    -- A finished job takes no signal, but a raise repeating the value it holds is already in state, whenever it
    -- comes. It still takes a child's latch, which a restart of it reads, and is not woken.
    IF
        v_from_status IN (100 /* JobStatus.Succeeded */, 200 /* JobStatus.Failed */, 220 /* JobStatus.Cancelled */)
        AND p_checkpoint_kind_code <> 50 /* CheckpointKind.Child */
    THEN
        RETURN QUERY SELECT
            CASE
                WHEN EXISTS (
                    SELECT 1
                    FROM {{schema}}.checkpoints js
                    WHERE
                        js.job_id = p_job_id
                        AND js.checkpoint_kind_code = p_checkpoint_kind_code
                        AND js.checkpoint_name = p_checkpoint_name
                        AND js.checkpoint_status_code = 110 /* CheckpointStatus.Set */
                        AND js.value_format_id = p_value_format_id
                        AND js.value IS NOT DISTINCT FROM p_value
                )
                    THEN 6 /* ControlAction.AlreadyInState */
                ELSE 3 /* ControlAction.Rejected */
            END::SMALLINT,
            v_from_status;
        RETURN;
    END IF;

    SELECT js.checkpoint_status_code, js.value_format_id, js.value, js.due_at_utc INTO v_existing, v_fmt, v_val, v_due
    FROM {{schema}}.checkpoints js
    WHERE
        js.job_id = p_job_id
        AND js.checkpoint_kind_code = p_checkpoint_kind_code
        AND js.checkpoint_name = p_checkpoint_name
    FOR UPDATE;

    -- A child latch for an outcome the child no longer holds writes nothing: the child was restarted since, and its
    -- next landing raises the latch itself. A purged child has no row, and its latch is raised.
    IF v_child_status <> p_child_status THEN
        RETURN QUERY SELECT 3 /* ControlAction.Rejected */::SMALLINT, v_from_status;
        RETURN;
    END IF;

    /* First raise wins: a signal never changes once raised, so a repeat writes nothing. The same value again is
       already in state; another value, or a raise past the wait's deadline, settled Expired or still Pending, is
       rejected: the deadline is the cutoff, not the job's next entry. */
    /* A child's latch is exempt, since a restarted child lands again. */
    IF
        p_checkpoint_kind_code <> 50 /* CheckpointKind.Child */
        AND (
            v_existing IN (110 /* CheckpointStatus.Set */, 150 /* CheckpointStatus.Expired */)
            OR (v_existing = 10 /* CheckpointStatus.Pending */ AND v_due <= v_now)
        )
    THEN
        RETURN QUERY SELECT
            CASE
                WHEN v_existing = 110 /* CheckpointStatus.Set */ AND v_fmt = p_value_format_id AND v_val IS NOT DISTINCT FROM p_value
                    THEN 6 /* ControlAction.AlreadyInState */
                ELSE 3 /* ControlAction.Rejected */
            END::SMALLINT,
            v_from_status;
        RETURN;
    END IF;

    /* No revival: an Expired latch already resolved the wait TimedOut, so a late child latch writes no value and
       releases no job. The landing still happened, so it is still recorded: the event below carries a message saying
       why it changed nothing, and the verb reports the job's unchanged status. */
    /* COALESCE, not a bare comparison: a first raise has no checkpoint at all, and NULL = 150 is unknown, which
       would skip the upsert below rather than take it. */
    v_expired := COALESCE(v_existing = 150 /* CheckpointStatus.Expired */, FALSE);
    -- A child's landing names the child as its parent named it, and how it ended; one with no name, or purged, by
    -- its ref.
    v_child_ref := 'job_' || replace(p_child_job_ref::text, '-', '');
    v_landing := COALESCE(
        p_event_message,
        'Child '
        || COALESCE((SELECT '''' || c.idempotency_key || '''' FROM {{schema}}.jobs c WHERE c.job_ref = p_child_job_ref), v_child_ref)
        || ' '
        || CASE p_child_status
            WHEN 100 /* JobStatus.Succeeded */ THEN 'succeeded'
            WHEN 200 /* JobStatus.Failed */ THEN 'failed'
            ELSE 'cancelled'
        END || '.'
    );
    v_message := CASE
        WHEN v_expired
            THEN LEFT(COALESCE(v_landing || ' ', '') || 'Signal not applied: the wait had already expired.', 512)
        ELSE v_landing END;

    IF NOT v_expired THEN
        INSERT INTO {{schema}}.checkpoints (
            job_id,
            checkpoint_kind_code,
            checkpoint_name,
            checkpoint_status_code,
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
            110 /* CheckpointStatus.Set */,
            p_value_format_id,
            p_value,
            NULL,
            v_now,
            v_now,
            0)
        ON CONFLICT (job_id, checkpoint_kind_code, checkpoint_name) DO UPDATE SET
            checkpoint_status_code = 110 /* CheckpointStatus.Set */,
            value_format_id = EXCLUDED.value_format_id,
            value = EXCLUDED.value,
            execution_number = NULL,
            modified_at_utc = v_now,
            version = {{schema}}.checkpoints.version + 1;
    END IF;

    IF v_event_recording = 20 /* EventRecording.Audit */ THEN
        -- The raise names what was raised: a signal by its name, a child's latch by the child's ref and how it ended.
        -- That it released the job is the reason of the job.resumed beside it. A signal's name is dotted kebab ASCII.
        v_details := CASE
            WHEN p_child_job_ref IS NULL THEN convert_to('{"signal":"' || p_checkpoint_name || '"}', 'UTF8')
            ELSE convert_to(
                json_strip_nulls(json_build_object(
                    'child', v_child_ref,
                    'status', CASE p_child_status
                        WHEN 100 /* JobStatus.Succeeded */ THEN 'succeeded'
                        WHEN 200 /* JobStatus.Failed */ THEN 'failed'
                        ELSE 'cancelled'
                    END
                ))::text,
                'UTF8'
            )
        END;
        INSERT INTO {{schema}}.events (
            event_code,
            created_at_utc,
            namespace_id,
            entity_code,
            entity_id,
            definition_id,
            tenant_id,
            lineage_root_job_id,
            execution_number,
            event_message,
            actor,
            details_format_id,
            details)
        VALUES (
            22 /* EventCode.JobSignalRaised */,
            v_now,
            v_namespace_id,
            4 /* EntityKind.Job */,
            p_job_id,
            v_definition_id,
            v_tenant_id,
            v_lineage_root_job_id,
            v_execution_number,
            v_message,
            p_actor,
            CASE WHEN v_details IS NULL THEN 0 /* JobPayloadFormat.None */ ELSE 1 /* JobPayloadFormat.Json */ END,
            v_details);
    END IF;

    -- Only the checkpoint the job waits on releases it; any other raise is stored for the wait that will read it.
    IF v_from_status = 20 /* JobStatus.Suspended */ AND v_existing = 10 /* CheckpointStatus.Pending */ THEN
        UPDATE {{schema}}.jobs_state
        SET
            job_status_code = 10 /* JobStatus.Ready */,
            next_run_at_utc = v_now,
            modified_at_utc = v_now,
            version = version + 1
        WHERE job_id = p_job_id;

        IF v_event_recording = 20 /* EventRecording.Audit */ THEN
            INSERT INTO {{schema}}.events (
                event_code,
                created_at_utc,
                namespace_id,
                entity_code,
                entity_id,
                definition_id,
                tenant_id,
                lineage_root_job_id,
                execution_number,
                event_message,
                actor,
                details_format_id,
                details)
            VALUES (
                20 /* EventCode.JobResumed */,
                v_now,
                v_namespace_id,
                4 /* EntityKind.Job */,
                p_job_id,
                v_definition_id,
                v_tenant_id,
                v_lineage_root_job_id,
                v_execution_number,
                v_landing,
                p_actor,
                p_details_format_id,
                p_details);
        END IF;

        RETURN QUERY SELECT 1 /* ControlAction.Applied */::SMALLINT, 10 /* JobStatus.Ready */::SMALLINT;
        RETURN;
    END IF;

    RETURN QUERY SELECT 1 /* ControlAction.Applied */::SMALLINT, v_from_status;
END;
$$;
