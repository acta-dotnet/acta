/* The target row is locked first, so tag writes on one target run one at a time. The lock hands the target's id
   on rather than a later statement reading it again, since a tenant or namespace the lock did not find may be
   created in between. */
/* One batch, one transaction; only the final SELECT selects a column. */
SELECT FROM set_config(
    'acta.remove_tag_target',
    (
        ARRAY(
            SELECT remove_tag_lock.tenant_id::BIGINT
            FROM {{schema}}.tenants remove_tag_lock
            WHERE @p_entity_code = 6 /* EntityKind.Tenant */ AND remove_tag_lock.tenant_name = @p_lookup_name
            FOR UPDATE
        )
        || ARRAY(
            SELECT remove_tag_lock.namespace_id::BIGINT
            FROM {{schema}}.namespaces remove_tag_lock
            WHERE @p_entity_code = 5 /* EntityKind.Namespace */ AND remove_tag_lock.namespace_name = @p_lookup_name
            FOR UPDATE
        )
        || ARRAY(
            SELECT remove_tag_lock.definition_id::BIGINT
            FROM {{schema}}.definitions remove_tag_lock
            WHERE @p_entity_code = 3 /* EntityKind.Definition */ AND remove_tag_lock.definition_id = @p_lookup_id
            FOR UPDATE
        )
        || ARRAY(
            SELECT remove_tag_lock.job_id
            FROM {{schema}}.jobs remove_tag_lock
            WHERE @p_entity_code = 4 /* EntityKind.Job */ AND remove_tag_lock.job_id = @p_lookup_id
            -- FOR NO KEY UPDATE, the lock a foreign-key check passes (docs/sql-internals.md, "Job lock order").
            FOR NO KEY UPDATE
        )
    )::TEXT,
    true
);

DELETE FROM {{schema}}.tags t
USING unnest(current_setting('acta.remove_tag_target')::BIGINT[]) AS x (entity_id)
CROSS JOIN jsonb_array_elements(@p_items_json::JSONB) item
WHERE t.entity_code = @p_entity_code AND t.entity_id = x.entity_id AND t.tag_name = item->>'tag_name';

SELECT
    CASE
        WHEN cardinality(current_setting('acta.remove_tag_target')::BIGINT[]) > 0 THEN 1 /* ControlAction.Applied */
        ELSE 2 /* ControlAction.NotFound */
    END::SMALLINT AS action;
