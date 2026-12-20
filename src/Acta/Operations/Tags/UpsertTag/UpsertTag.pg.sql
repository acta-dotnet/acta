/* The target row is locked first, so tag writes on one target run one at a time. The lock hands the target's id
   on rather than a later statement reading it again, since a tenant or namespace the lock did not find may be
   created in between. */
/* One batch, one transaction; only the final SELECT selects a column. */
SELECT FROM set_config(
    'acta.upsert_tag_target',
    (
        ARRAY(
            SELECT upsert_tag_lock.tenant_id::BIGINT
            FROM {{schema}}.tenants upsert_tag_lock
            WHERE @p_entity_code = 6 /* EntityKind.Tenant */ AND upsert_tag_lock.tenant_name = @p_lookup_name
            FOR UPDATE
        )
        || ARRAY(
            SELECT upsert_tag_lock.namespace_id::BIGINT
            FROM {{schema}}.namespaces upsert_tag_lock
            WHERE @p_entity_code = 5 /* EntityKind.Namespace */ AND upsert_tag_lock.namespace_name = @p_lookup_name
            FOR UPDATE
        )
        || ARRAY(
            SELECT upsert_tag_lock.definition_id::BIGINT
            FROM {{schema}}.definitions upsert_tag_lock
            WHERE @p_entity_code = 3 /* EntityKind.Definition */ AND upsert_tag_lock.definition_id = @p_lookup_id
            FOR UPDATE
        )
        || ARRAY(
            SELECT upsert_tag_lock.job_id
            FROM {{schema}}.jobs upsert_tag_lock
            WHERE @p_entity_code = 4 /* EntityKind.Job */ AND upsert_tag_lock.job_id = @p_lookup_id
            -- FOR NO KEY UPDATE, the lock a foreign-key check passes (docs/sql-internals.md, "Job lock order").
            FOR NO KEY UPDATE
        )
    )::TEXT,
    true
);

/* A new name past the cap is refused before anything is written. */
/* The anonymous block only raises. */
SELECT FROM set_config(
    'acta.upsert_tag_over_cap',
    EXISTS (
        SELECT 1
        FROM unnest(current_setting('acta.upsert_tag_target')::BIGINT[]) AS x (entity_id)
        WHERE
            EXISTS (
                SELECT 1
                FROM jsonb_array_elements(@p_items_json::JSONB) item
                WHERE NOT EXISTS (
                    SELECT 1 FROM {{schema}}.tags t
                    WHERE t.entity_code = @p_entity_code AND t.entity_id = x.entity_id AND t.tag_name = item->>'tag_name'
                )
            )
            AND (SELECT COUNT(*) FROM {{schema}}.tags t WHERE t.entity_code = @p_entity_code AND t.entity_id = x.entity_id) >= 32
    )::TEXT,
    true
);

DO $$
BEGIN
    IF current_setting('acta.upsert_tag_over_cap')::BOOLEAN THEN
        RAISE EXCEPTION 'ACTA:TAG_CAP:A target may carry at most 32 tags.';
    END IF;
END
$$;

INSERT INTO {{schema}}.tags (entity_code, entity_id, tag_name, tag_value, tag_value_search)
SELECT @p_entity_code, x.entity_id, item->>'tag_name', item->>'tag_value', item->>'tag_value_search'
FROM unnest(current_setting('acta.upsert_tag_target')::BIGINT[]) AS x (entity_id)
CROSS JOIN jsonb_array_elements(@p_items_json::JSONB) item
ON CONFLICT (entity_code, entity_id, tag_name) DO UPDATE SET
    tag_value = EXCLUDED.tag_value,
    tag_value_search = EXCLUDED.tag_value_search;

SELECT
    CASE
        WHEN cardinality(current_setting('acta.upsert_tag_target')::BIGINT[]) > 0 THEN 1 /* ControlAction.Applied */
        ELSE 2 /* ControlAction.NotFound */
    END::SMALLINT AS action;
