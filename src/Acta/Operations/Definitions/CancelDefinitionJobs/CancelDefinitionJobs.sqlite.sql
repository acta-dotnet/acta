/* One pass of a retire: the retired definition's parked jobs with the lowest ids after @p_after_job_id, at most
   @p_pass_size of them. A short slice ends the drain. */
/* SQLite admits one writer at a time, so nothing joins or leaves the slice before the UPDATE below. */
DROP TABLE IF EXISTS temp._cancel_definition_jobs_slice;

CREATE TEMP TABLE _cancel_definition_jobs_slice AS
SELECT
    j.job_id,
    j.parent_job_id,
    j.job_ref,
    j.namespace_id,
    j.tenant_id,
    j.definition_id,
    j.event_recording_code,
    COALESCE(j.lineage_root_job_id, j.job_id) AS lineage_root_job_id,
    r.execution_number,
    r.lane_id
FROM {{schema}}.jobs j
JOIN {{schema}}.jobs_state r ON r.job_id = j.job_id
WHERE
    -- Unary + keeps SQLite on the rowid cursor walk instead of sorting ix_jobs_namespace_created without sqlite_stat1.
    +j.namespace_id = @p_namespace_id
    AND j.definition_id = @p_definition_id
    AND j.job_id > @p_after_job_id
    AND j.job_kind_code <> 20 /* JobKind.Permanent */
    AND r.job_status_code IN (
        10 /* JobStatus.Ready */, 15 /* JobStatus.Blocked */, 20 /* JobStatus.Suspended */, 30 /* JobStatus.Paused */, 40 /* JobStatus.Idle */
    )
    AND EXISTS (
        SELECT 1
        FROM {{schema}}.definitions jd
        WHERE
            jd.definition_id = @p_definition_id
            AND jd.namespace_id = @p_namespace_id
            AND jd.definition_status_code = 240 /* DefinitionStatus.Retired */
    )
ORDER BY j.job_id
LIMIT @p_pass_size;

UPDATE {{schema}}.jobs_state
SET
    job_status_code = 220 /* JobStatus.Cancelled */,
    next_run_at_utc = NULL,
    leased_by_worker_id = NULL,
    lease_expires_at_utc = NULL,
    retention_until_utc = {{now}} + (SELECT jd.retention_seconds_effective FROM {{schema}}.definitions jd WHERE jd.definition_id = @p_definition_id) * 1000,
    modified_at_utc = {{now}},
    version = version + 1
WHERE job_id IN (SELECT p.job_id FROM temp._cancel_definition_jobs_slice p);

-- A cancelled charged root's outstanding firing settles with it.
DROP TABLE IF EXISTS temp._cancel_definition_jobs_settled;

CREATE TEMP TABLE _cancel_definition_jobs_settled AS
SELECT cp.job_id
FROM {{schema}}.checkpoints cp
WHERE
    cp.checkpoint_kind_code = 60 /* CheckpointKind.Firing */
    AND cp.checkpoint_name = 'sys.firing'
    AND cp.checkpoint_status_code = 10 /* CheckpointStatus.Pending */
    AND cp.job_id IN (SELECT p.job_id FROM temp._cancel_definition_jobs_slice p);

UPDATE {{schema}}.checkpoints
SET
    checkpoint_status_code = 220 /* CheckpointStatus.Cancelled */,
    execution_number = NULL,
    modified_at_utc = {{now}},
    version = version + 1
WHERE
    checkpoint_kind_code = 60 /* CheckpointKind.Firing */
    AND checkpoint_name = 'sys.firing'
    AND job_id IN (SELECT s.job_id FROM temp._cancel_definition_jobs_settled s);

-- Each envelope settled above releases its schedule's capacity. The retire exhausted the schedule, so no
-- admission waits for the release.
UPDATE {{schema}}.schedules_state AS st
SET
    outstanding_count = st.outstanding_count - c.settled,
    modified_at_utc = {{now}},
    version = st.version + 1
FROM (
    SELECT j.schedule_id, COUNT(*) AS settled
    FROM temp._cancel_definition_jobs_settled s
    JOIN {{schema}}.jobs j ON j.job_id = s.job_id
    WHERE j.schedule_id IS NOT NULL
    GROUP BY j.schedule_id
) c
WHERE st.schedule_id = c.schedule_id;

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
SELECT
    8 /* EventCode.JobCancelled */,
    {{now}},
    p.namespace_id,
    4 /* EntityKind.Job */,
    p.job_id,
    p.definition_id,
    p.tenant_id,
    p.lineage_root_job_id,
    p.execution_number,
    @p_event_message,
    @p_actor,
    @p_details_format_id,
    @p_details
FROM temp._cancel_definition_jobs_slice p
WHERE p.event_recording_code = 20 /* EventRecording.Audit */;

/* Once the slice's parked jobs are cancelled, each of its lanes hands on to its first unfinished member by
   position if that member is Blocked and no member runs. A member of the retired definition handed on here is
   cancelled by a later pass, or by a claim once its worker has heard of the retire. */
/* This is the last write, so the final SELECT's changes() counts its promotions. */
UPDATE {{schema}}.jobs_state
SET
    job_status_code = 10 /* JobStatus.Ready */,
    next_run_at_utc = MAX(next_run_at_utc, {{now}}),
    modified_at_utc = {{now}},
    version = version + 1
WHERE
    job_status_code = 15 /* JobStatus.Blocked */
    AND NOT EXISTS (
        SELECT 1
        FROM {{schema}}.jobs_state o
        WHERE
            o.lane_id = {{schema}}_jobs_state.lane_id
            AND o.lane_id IS NOT NULL
            AND o.job_status_code IN (
                10 /* JobStatus.Ready */, 20 /* JobStatus.Suspended */,
                50 /* JobStatus.Executing */
            )
    )
    AND job_id IN (
        SELECT (
            SELECT m.job_id
            FROM {{schema}}.jobs_state m
            WHERE
                m.lane_id = l.lane_id
                AND m.lane_id IS NOT NULL
                AND m.job_status_code IN (
                    10 /* JobStatus.Ready */, 15 /* JobStatus.Blocked */, 20 /* JobStatus.Suspended */,
                    30 /* JobStatus.Paused */, 50 /* JobStatus.Executing */
                )
            ORDER BY m.lane_position
            LIMIT 1
        )
        FROM (SELECT DISTINCT p.lane_id FROM temp._cancel_definition_jobs_slice p WHERE p.lane_id IS NOT NULL) l
    );

SELECT
    (SELECT CASE WHEN COUNT(*) = @p_pass_size THEN MAX(s.job_id) END FROM temp._cancel_definition_jobs_slice s) AS next_after_job_id,
    p.job_id,
    p.parent_job_id,
    p.job_ref,
    CASE WHEN changes() > 0 THEN 1 ELSE 0 END AS lane_promoted
FROM (SELECT 1 AS one) q
LEFT JOIN temp._cancel_definition_jobs_slice p ON 1 = 1;
