/* Unreferenced lanes, locked in id order skipping a lane an enqueue or settle holds, then re-checked under the
   lock (docs/sql-internals.md, "Lane lock order"). */
/* One batch, one transaction; only the final SELECT selects a column. The re-check is a statement of its own,
   which reads what committed before the lock (same doc, "A read after a lock"). */
SELECT FROM set_config('acta.purge_unused_lanes_ids', ARRAY(SELECT purge_unused_lanes_lock.lane_id FROM (
    SELECT l.lane_id
    FROM {{schema}}.lanes l
    WHERE
        l.namespace_id = @p_namespace_id
        AND NOT EXISTS (SELECT 1 FROM {{schema}}.jobs_state r WHERE r.lane_id = l.lane_id)
    ORDER BY l.lane_id
    LIMIT @p_batch_size
    FOR UPDATE SKIP LOCKED
) purge_unused_lanes_lock)::TEXT, true);

WITH deleted AS (
    DELETE FROM {{schema}}.lanes l
    WHERE
        l.lane_id = ANY (current_setting('acta.purge_unused_lanes_ids')::BIGINT[])
        AND NOT EXISTS (SELECT 1 FROM {{schema}}.jobs_state r WHERE r.lane_id = l.lane_id)
    RETURNING 1
)
SELECT count(*)::INT4 AS deleted_count FROM deleted;
