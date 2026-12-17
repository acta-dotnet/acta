/* Lock order: a slot's schedule lock, the lane, then the job's rows (docs/sql-internals.md, "Schedule lock" and
   "Lane lock order"). Kind, namespace and lane_id never change, so the unlocked reads that find them are safe. */
/* One batch, one transaction; only the final SELECT selects a column. */

-- A slot's manual firing is an admission, so it holds the namespace's schedule lock, shared, as a trigger does.
SELECT
FROM {{schema}}.jobs j, pg_advisory_xact_lock_shared({{schedules_lock_key}}, j.namespace_id) AS reschedule_job_lock
WHERE j.job_id = @p_job_id AND j.job_kind_code = 20 /* JobKind.Permanent */;

-- The lane is written back as locked (docs/sql-internals.md, "A read after a lock").
WITH reschedule_job_lock AS (
    SELECT l.lane_id
    FROM {{schema}}.lanes l
    WHERE l.lane_id = (SELECT r.lane_id FROM {{schema}}.jobs_state r WHERE r.job_id = @p_job_id)
    FOR UPDATE
)
UPDATE {{schema}}.lanes l
SET last_position = l.last_position
FROM reschedule_job_lock k
WHERE l.lane_id = k.lane_id;

-- The lock hands the job's id on rather than a later statement finding the job again, so a job the lock did not find
-- stays NotFound even when its enqueue commits in between.
SELECT
FROM set_config('acta.reschedule_job_target', ARRAY(
    SELECT reschedule_job_lock.job_id
    FROM (
        SELECT r.job_id
        FROM {{schema}}.jobs_state r
        JOIN {{schema}}.jobs j ON j.job_id = r.job_id
        WHERE r.job_id = @p_job_id
        FOR UPDATE OF r, j
    ) reschedule_job_lock
)::TEXT, true);

-- Decided after the locks, so a firing that the job row's holder settled while this reschedule waited reads settled.
SELECT
FROM set_config('acta.reschedule_job_decision', COALESCE((
    SELECT json_agg(x)::text
    FROM (
        SELECT
            f.from_status, f.from_version, f.namespace_id, f.lineage_root_job_id, f.definition_id, f.tenant_id,
            f.execution_number, f.to_status, f.fires,
            /* A slot's manual firing is an admission, so a suspended namespace takes none; a slot mid-firing still moves its
               instant. */
            /* The namespace is read here after the lock a suspension holds exclusive. */
            f.applies AND NOT (
                f.fires
                AND NOT EXISTS (
                    SELECT 1
                    FROM {{schema}}.namespaces n
                    WHERE n.namespace_id = f.namespace_id AND n.namespace_status_code = 10 /* NamespaceStatus.Active */
                )
            ) AS applies
        FROM (
            SELECT
                r.job_status_code AS from_status, r.version AS from_version, j.namespace_id, COALESCE(j.lineage_root_job_id, j.job_id) AS lineage_root_job_id,
                j.definition_id, j.tenant_id, r.execution_number,
                -- A laned job is rescheduled Blocked while another member runs, or when it was not running and an older member
                -- is unfinished (docs/sql-internals.md, "Lane lock order"). A Blocked job's new instant applies once it is
                -- promoted.
                CASE
                    WHEN r.lane_id IS NOT NULL AND EXISTS (
                        SELECT 1
                        FROM {{schema}}.jobs_state o
                        WHERE
                            o.lane_id = r.lane_id
                            AND o.lane_id IS NOT NULL
                            AND o.job_status_code IN (
                                10 /* JobStatus.Ready */, 15 /* JobStatus.Blocked */, 20 /* JobStatus.Suspended */,
                                30 /* JobStatus.Paused */, 50 /* JobStatus.Executing */
                            )
                            AND o.job_id <> @p_job_id
                            AND (
                                o.job_status_code IN (
                                    10 /* JobStatus.Ready */, 20 /* JobStatus.Suspended */,
                                    50 /* JobStatus.Executing */
                                )
                                OR (
                                    r.job_status_code NOT IN (10 /* JobStatus.Ready */, 20 /* JobStatus.Suspended */)
                                    AND o.lane_position < r.lane_position
                                )
                            )
                    ) THEN 15 /* JobStatus.Blocked */
                    ELSE 10 /* JobStatus.Ready */
                END AS to_status,
                /* An Idle or Paused permanent slot with no firing outstanding takes a manual firing at the instant; a slot
                   mid-firing moves its instant like any waiting job. */
                /* Idle applies to a permanent slot alone. */
                j.job_kind_code = 20 /* JobKind.Permanent */
                    AND r.job_status_code IN (40 /* JobStatus.Idle */, 30 /* JobStatus.Paused */)
                    AND NOT EXISTS (
                        SELECT 1
                        FROM {{schema}}.checkpoints cp
                        WHERE cp.job_id = j.job_id AND cp.checkpoint_kind_code = 60 /* CheckpointKind.Firing */
                            AND cp.checkpoint_name = 'sys.firing' AND cp.checkpoint_status_code = 10 /* CheckpointStatus.Pending */
                    ) AS fires,
                (
                    r.job_status_code IN (
                        30 /* JobStatus.Paused */, 20 /* JobStatus.Suspended */, 10 /* JobStatus.Ready */, 15 /* JobStatus.Blocked */
                    )
                    OR (r.job_status_code = 40 /* JobStatus.Idle */ AND j.job_kind_code = 20 /* JobKind.Permanent */)
                )
                -- A retired definition's slot is inert: no manual firing until a build that carries the definition starts.
                AND NOT (
                    j.job_kind_code = 20 /* JobKind.Permanent */
                    AND EXISTS (
                        SELECT 1 FROM {{schema}}.definitions d
                        WHERE d.definition_id = j.definition_id AND d.definition_status_code = 240 /* DefinitionStatus.Retired */
                    )
                ) AS applies
            FROM {{schema}}.jobs j
            JOIN {{schema}}.jobs_state r ON r.job_id = j.job_id
            WHERE j.job_id = ANY (current_setting('acta.reschedule_job_target')::BIGINT[])
        ) f
    ) x
), '[]'), true);

-- A null instant is now; a manual firing starts with a fresh failure budget.
UPDATE {{schema}}.jobs_state AS r
SET
    next_run_at_utc = COALESCE(@p_next_run_at_utc, now()),
    job_status_code = s.to_status,
    failure_count = CASE WHEN s.fires THEN 0 ELSE r.failure_count END,
    modified_at_utc = now(),
    version = r.version + 1
FROM json_to_recordset(current_setting('acta.reschedule_job_decision')::json) AS s (
    from_version BIGINT, to_status SMALLINT, fires BOOLEAN, applies BOOLEAN)
WHERE
    r.job_id = @p_job_id
    AND (@p_expected_version IS NULL OR s.from_version = @p_expected_version)
    AND s.applies;

-- The manual envelope replaces the settled one of the slot's previous firing.
INSERT INTO {{schema}}.checkpoints (
    job_id, checkpoint_kind_code, checkpoint_name, checkpoint_status_code,
    value_format_id, value, execution_number, created_at_utc, modified_at_utc, version)
SELECT
    @p_job_id, 60 /* CheckpointKind.Firing */, 'sys.firing', 10 /* CheckpointStatus.Pending */,
    1 /* JobPayloadFormat.Json */, convert_to(@p_envelope, 'UTF8'), NULL, now(), now(), 0
FROM json_to_recordset(current_setting('acta.reschedule_job_decision')::json) AS s (
    from_version BIGINT, fires BOOLEAN, applies BOOLEAN)
WHERE s.fires AND s.applies AND (@p_expected_version IS NULL OR s.from_version = @p_expected_version)
ON CONFLICT (job_id, checkpoint_kind_code, checkpoint_name) DO UPDATE SET
    checkpoint_status_code = EXCLUDED.checkpoint_status_code,
    value_format_id = EXCLUDED.value_format_id,
    value = EXCLUDED.value,
    execution_number = NULL,
    modified_at_utc = now(),
    version = {{schema}}.checkpoints.version + 1;

INSERT INTO {{schema}}.events (
    event_code, created_at_utc, namespace_id,
    entity_code, entity_id,
    definition_id, tenant_id, lineage_root_job_id,
    execution_number,
    event_message, actor, details_format_id, details
)
SELECT
    18 /* EventCode.JobRescheduled */, now(), s.namespace_id,
    4 /* EntityKind.Job */, @p_job_id,
    s.definition_id, s.tenant_id, s.lineage_root_job_id,
    s.execution_number,
    @p_event_message, @p_actor, @p_details_format_id, @p_details
FROM json_to_recordset(current_setting('acta.reschedule_job_decision')::json) AS s (
    from_version BIGINT, namespace_id INT4, lineage_root_job_id BIGINT, definition_id INT4, tenant_id INT4, execution_number BIGINT,
    applies BOOLEAN)
WHERE
    (@p_expected_version IS NULL OR s.from_version = @p_expected_version)
    AND s.applies;

SELECT
    CASE
        WHEN s.from_status IS NULL THEN 2 /* ControlAction.NotFound */
        WHEN @p_expected_version IS NOT NULL AND s.from_version <> @p_expected_version THEN 5 /* ControlAction.VersionConflict */
        WHEN NOT s.applies THEN 3 /* ControlAction.Rejected */
        ELSE 1 /* ControlAction.Applied */
    END::SMALLINT AS action,
    CASE
        WHEN s.from_status IS NULL THEN NULL
        WHEN @p_expected_version IS NOT NULL AND s.from_version <> @p_expected_version THEN s.from_status
        WHEN NOT s.applies THEN s.from_status
        ELSE s.to_status
    END AS status,
    CASE
        WHEN s.from_status IS NULL THEN NULL
        WHEN @p_expected_version IS NOT NULL AND s.from_version <> @p_expected_version THEN s.from_version
        WHEN NOT s.applies THEN s.from_version
        ELSE s.from_version + 1
    END AS version
FROM (SELECT 1) one
LEFT JOIN json_to_recordset(current_setting('acta.reschedule_job_decision')::json) AS s (
    from_status SMALLINT, from_version BIGINT, to_status SMALLINT, applies BOOLEAN) ON true;
