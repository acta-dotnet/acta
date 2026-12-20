/* The target row is locked first, so tag writes on one target run one at a time. The lock hands the target's id
   on rather than a later statement reading it again, since a tenant or namespace the lock did not find may be
   created in between. */
/* One batch, one transaction; only the final SELECT selects a column. */
SELECT FROM set_config(
    'acta.replace_tags_target',
    (
        ARRAY(
            SELECT replace_tags_lock.tenant_id::BIGINT
            FROM {{schema}}.tenants replace_tags_lock
            WHERE @p_entity_code = 6 /* EntityKind.Tenant */ AND replace_tags_lock.tenant_name = @p_lookup_name
            FOR UPDATE
        )
        || ARRAY(
            SELECT replace_tags_lock.namespace_id::BIGINT
            FROM {{schema}}.namespaces replace_tags_lock
            WHERE @p_entity_code = 5 /* EntityKind.Namespace */ AND replace_tags_lock.namespace_name = @p_lookup_name
            FOR UPDATE
        )
        || ARRAY(
            SELECT replace_tags_lock.definition_id::BIGINT
            FROM {{schema}}.definitions replace_tags_lock
            WHERE @p_entity_code = 3 /* EntityKind.Definition */ AND replace_tags_lock.definition_id = @p_lookup_id
            FOR UPDATE
        )
        || ARRAY(
            SELECT replace_tags_lock.job_id
            FROM {{schema}}.jobs replace_tags_lock
            WHERE @p_entity_code = 4 /* EntityKind.Job */ AND replace_tags_lock.job_id = @p_lookup_id
            -- FOR NO KEY UPDATE, the lock a foreign-key check passes (docs/sql-internals.md, "Job lock order").
            FOR NO KEY UPDATE
        )
    )::TEXT,
    true
);

DELETE FROM {{schema}}.tags t
USING unnest(current_setting('acta.replace_tags_target')::BIGINT[]) AS x (entity_id)
WHERE t.entity_code = @p_entity_code AND t.entity_id = x.entity_id;

INSERT INTO {{schema}}.tags (entity_code, entity_id, tag_name, tag_value, tag_value_search)
SELECT @p_entity_code, x.entity_id, item->>'tag_name', item->>'tag_value', item->>'tag_value_search'
FROM unnest(current_setting('acta.replace_tags_target')::BIGINT[]) AS x (entity_id)
CROSS JOIN jsonb_array_elements(@p_items_json::JSONB) item;

SELECT
    CASE
        WHEN cardinality(current_setting('acta.replace_tags_target')::BIGINT[]) > 0 THEN 1 /* ControlAction.Applied */
        ELSE 2 /* ControlAction.NotFound */
    END::SMALLINT AS action;
