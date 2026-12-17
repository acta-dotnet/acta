/* No revival: an Expired latch already resolved the wait TimedOut, so a late child latch writes no value and
   releases no job. The landing still happened, so it is still recorded: the event below carries a message saying
   why it changed nothing, and the verb reports the job's unchanged status. */
/* SQLite captures the pre-state first because the upsert overwrites it. */
DROP TABLE IF EXISTS temp._raise_expired;

CREATE TEMP TABLE _raise_expired AS
SELECT 1 AS expired
FROM {{schema}}.checkpoints c
WHERE
    c.job_id = @p_job_id
    AND c.checkpoint_kind_code = @p_checkpoint_kind_code
    AND c.checkpoint_name = @p_checkpoint_name
    AND c.checkpoint_status_code = 150 /* CheckpointStatus.Expired */;

/* Only the checkpoint the job waits on releases it; any other raise is stored for the wait that will read it. */
/* SQLite captures whether it was Pending before the upsert, which overwrites that too. */
DROP TABLE IF EXISTS temp._raise_pending;

CREATE TEMP TABLE _raise_pending AS
SELECT 1 AS pending
FROM {{schema}}.checkpoints c
WHERE
    c.job_id = @p_job_id
    AND c.checkpoint_kind_code = @p_checkpoint_kind_code
    AND c.checkpoint_name = @p_checkpoint_name
    AND c.checkpoint_status_code = 10 /* CheckpointStatus.Pending */;

-- A child latch for an outcome the child no longer holds writes nothing: the child was restarted since, and its
-- next landing raises the latch itself. A purged child has no row, and its latch is raised.
DROP TABLE IF EXISTS temp._raise_stale;
CREATE TEMP TABLE _raise_stale AS
SELECT 1 AS stale
FROM {{schema}}.jobs cj
JOIN {{schema}}.jobs_state c ON c.job_id = cj.job_id
WHERE @p_child_job_ref IS NOT NULL AND cj.job_ref = @p_child_job_ref AND c.job_status_code <> @p_child_status;

/* First raise wins: a signal never changes once raised, so a repeat writes nothing. The same value again is
   already in state; another value, or a raise past the wait's deadline, settled Expired or still Pending, is
   rejected: the deadline is the cutoff, not the job's next entry. */
/* A child's latch is exempt, since a restarted child lands again. */
DROP TABLE IF EXISTS temp._raise_settled;
CREATE TEMP TABLE _raise_settled AS
SELECT
    CASE
        WHEN
            c.checkpoint_status_code = 110 /* CheckpointStatus.Set */
            AND c.value_format_id = @p_value_format_id
            AND c.value IS @p_value
            THEN 6 /* ControlAction.AlreadyInState */
        ELSE 3 /* ControlAction.Rejected */
    END AS action
FROM {{schema}}.checkpoints c
WHERE
    c.job_id = @p_job_id
    AND c.checkpoint_kind_code = @p_checkpoint_kind_code
    AND c.checkpoint_name = @p_checkpoint_name
    AND @p_checkpoint_kind_code <> 50 /* CheckpointKind.Child */
    AND (
        c.checkpoint_status_code IN (110 /* CheckpointStatus.Set */, 150 /* CheckpointStatus.Expired */)
        OR (c.checkpoint_status_code = 10 /* CheckpointStatus.Pending */ AND c.due_at_utc <= {{now}})
    );

-- A child's landing names the child as its parent named it, and how it ended; one with no name, or purged, by
-- its ref.
DROP TABLE IF EXISTS temp._raise_landing;
CREATE TEMP TABLE _raise_landing AS
SELECT COALESCE(
    @p_event_message,
    'Child '
    || COALESCE(
        (SELECT '''' || c.idempotency_key || '''' FROM {{schema}}.jobs c WHERE c.job_ref = @p_child_job_ref),
        'job_' || replace(@p_child_job_ref, '-', '')
    )
    || ' '
    || CASE @p_child_status
        WHEN 100 /* JobStatus.Succeeded */ THEN 'succeeded'
        WHEN 200 /* JobStatus.Failed */ THEN 'failed'
        ELSE 'cancelled'
    END || '.'
) AS message;

INSERT INTO {{schema}}.checkpoints (
    job_id, checkpoint_kind_code, checkpoint_name, checkpoint_status_code, value_format_id, value, execution_number, modified_at_utc,
    version
)
SELECT
    @p_job_id,
    @p_checkpoint_kind_code,
    @p_checkpoint_name,
    110 /* CheckpointStatus.Set */,
    @p_value_format_id,
    @p_value,
    NULL,
    {{now}},
    0
WHERE
    EXISTS (
        SELECT 1 FROM {{schema}}.jobs j
        JOIN {{schema}}.jobs_state r ON r.job_id = j.job_id
        WHERE
            j.job_id = @p_job_id
            -- A finished job takes no signal, but a raise repeating the value it holds is already in state, whenever it
            -- comes. It still takes a child's latch, which a restart of it reads, and is not woken.
            AND (
                r.job_status_code NOT IN (100 /* JobStatus.Succeeded */, 200 /* JobStatus.Failed */, 220 /* JobStatus.Cancelled */)
                OR @p_checkpoint_kind_code = 50 /* CheckpointKind.Child */
            )
    )
    AND NOT EXISTS (SELECT 1 FROM temp._raise_expired)
    AND NOT EXISTS (SELECT 1 FROM temp._raise_stale)
    AND NOT EXISTS (SELECT 1 FROM temp._raise_settled)
ON CONFLICT (job_id, checkpoint_kind_code, checkpoint_name) DO UPDATE
SET
    checkpoint_status_code = 110 /* CheckpointStatus.Set */,
    value_format_id = @p_value_format_id,
    value = @p_value,
    execution_number = NULL,
    modified_at_utc = {{now}},
    version = {{schema}}.checkpoints.version + 1;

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
    details
)
SELECT
    22 /* EventCode.JobSignalRaised */,
    {{now}},
    j.namespace_id,
    4 /* EntityKind.Job */,
    j.job_id,
    j.definition_id,
    j.tenant_id,
    COALESCE(j.lineage_root_job_id, j.job_id),
    r.execution_number,
    CASE
        WHEN EXISTS (SELECT 1 FROM temp._raise_expired)
            THEN substr(COALESCE((SELECT m.message FROM temp._raise_landing m) || ' ', '') || 'Signal not applied: the wait had already expired.', 1, 512)
        ELSE (SELECT m.message FROM temp._raise_landing m)
    END,
    @p_actor,
    -- The raise names what was raised: a signal by its name, a child's latch by the child's ref and how it ended.
    -- That it released the job is the reason of the job.resumed beside it. A signal's name is dotted kebab ASCII.
    1 /* JobPayloadFormat.Json */,
    CASE
        WHEN @p_child_job_ref IS NULL THEN CAST('{"signal":"' || @p_checkpoint_name || '"}' AS BLOB)
        ELSE CAST(
            json_patch(
                '{}',
                json_object(
                    'child', 'job_' || replace(@p_child_job_ref, '-', ''),
                    'status', CASE @p_child_status
                        WHEN 100 /* JobStatus.Succeeded */ THEN 'succeeded'
                        WHEN 200 /* JobStatus.Failed */ THEN 'failed'
                        ELSE 'cancelled'
                    END
                )
            ) AS BLOB
        )
    END
FROM {{schema}}.jobs j
JOIN {{schema}}.jobs_state r ON r.job_id = j.job_id
WHERE
    j.job_id = @p_job_id
    AND (
        r.job_status_code NOT IN (100 /* JobStatus.Succeeded */, 200 /* JobStatus.Failed */, 220 /* JobStatus.Cancelled */)
        OR @p_checkpoint_kind_code = 50 /* CheckpointKind.Child */
    )
    AND j.event_recording_code = 20 /* EventRecording.Audit */
    AND NOT EXISTS (SELECT 1 FROM temp._raise_stale)
    AND NOT EXISTS (SELECT 1 FROM temp._raise_settled);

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
    details
)
SELECT
    20 /* EventCode.JobResumed */,
    {{now}},
    j.namespace_id,
    4 /* EntityKind.Job */,
    j.job_id,
    j.definition_id,
    j.tenant_id,
    COALESCE(j.lineage_root_job_id, j.job_id),
    r.execution_number,
    (SELECT m.message FROM temp._raise_landing m),
    @p_actor,
    @p_details_format_id,
    @p_details
FROM {{schema}}.jobs j
JOIN {{schema}}.jobs_state r ON r.job_id = j.job_id
WHERE
    j.job_id = @p_job_id
    AND r.job_status_code = 20 /* JobStatus.Suspended */
    AND j.event_recording_code = 20 /* EventRecording.Audit */
    AND EXISTS (SELECT 1 FROM temp._raise_pending)
    AND NOT EXISTS (SELECT 1 FROM temp._raise_stale)
    AND NOT EXISTS (SELECT 1 FROM temp._raise_settled);

UPDATE {{schema}}.jobs_state
SET
    job_status_code = 10 /* JobStatus.Ready */,
    next_run_at_utc = {{now}},
    modified_at_utc = {{now}},
    version = version + 1
WHERE
    job_id = @p_job_id
    AND job_status_code = 20 /* JobStatus.Suspended */
    AND EXISTS (SELECT 1 FROM temp._raise_pending)
    AND NOT EXISTS (SELECT 1 FROM temp._raise_stale)
    AND NOT EXISTS (SELECT 1 FROM temp._raise_settled);

SELECT
    CASE
        WHEN r.job_id IS NULL THEN 2 /* ControlAction.NotFound */
        WHEN EXISTS (SELECT 1 FROM temp._raise_stale) THEN 3 /* ControlAction.Rejected */
        -- SQLite answers from what the statements above settled: a finished job's repeat of the value it holds is
        -- already in state, whenever it comes.
        WHEN (SELECT s.action FROM temp._raise_settled s) = 6 /* ControlAction.AlreadyInState */ THEN 6 /* ControlAction.AlreadyInState */
        WHEN
            r.job_status_code IN (100 /* JobStatus.Succeeded */, 200 /* JobStatus.Failed */, 220 /* JobStatus.Cancelled */)
            AND @p_checkpoint_kind_code <> 50 /* CheckpointKind.Child */
            THEN 3 /* ControlAction.Rejected */
        WHEN EXISTS (SELECT 1 FROM temp._raise_settled) THEN (SELECT s.action FROM temp._raise_settled s)
        ELSE 1 /* ControlAction.Applied */
    END AS action,
    r.job_status_code AS status
FROM (SELECT @p_job_id AS job_id) probe
LEFT JOIN {{schema}}.jobs_state r ON r.job_id = @p_job_id;
