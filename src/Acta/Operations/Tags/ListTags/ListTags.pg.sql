/* One keyset page of the target's tags by name, in ordinal order. */
/* The name is ordered and compared under the "C" collation, so the pages run in ordinal order whatever the
   database's collation; the key still seeks the target, whose few tags sort after. */
WITH target (entity_id) AS (
    SELECT t.tenant_id::BIGINT
    FROM {{schema}}.tenants t
    WHERE @p_entity_code = 6 /* EntityKind.Tenant */ AND t.tenant_name = @p_lookup_name
    UNION ALL
    SELECT n.namespace_id::BIGINT
    FROM {{schema}}.namespaces n
    WHERE @p_entity_code = 5 /* EntityKind.Namespace */ AND n.namespace_name = @p_lookup_name
    UNION ALL
    SELECT d.definition_id::BIGINT
    FROM {{schema}}.definitions d
    WHERE @p_entity_code = 3 /* EntityKind.Definition */ AND d.definition_id = @p_lookup_id
    UNION ALL
    SELECT j.job_id
    FROM {{schema}}.jobs j
    WHERE @p_entity_code = 4 /* EntityKind.Job */ AND j.job_id = @p_lookup_id
)
SELECT tg.tag_name AS name, tg.tag_value AS value
FROM target x
INNER JOIN {{schema}}.tags tg ON tg.entity_code = @p_entity_code AND tg.entity_id = x.entity_id
WHERE @p_cursor_tag_name IS NULL OR tg.tag_name COLLATE "C" > @p_cursor_tag_name
ORDER BY tg.tag_name COLLATE "C"
LIMIT @p_take;

WITH target (entity_id) AS (
    SELECT t.tenant_id::BIGINT
    FROM {{schema}}.tenants t
    WHERE @p_entity_code = 6 /* EntityKind.Tenant */ AND t.tenant_name = @p_lookup_name
    UNION ALL
    SELECT n.namespace_id::BIGINT
    FROM {{schema}}.namespaces n
    WHERE @p_entity_code = 5 /* EntityKind.Namespace */ AND n.namespace_name = @p_lookup_name
    UNION ALL
    SELECT d.definition_id::BIGINT
    FROM {{schema}}.definitions d
    WHERE @p_entity_code = 3 /* EntityKind.Definition */ AND d.definition_id = @p_lookup_id
    UNION ALL
    SELECT j.job_id
    FROM {{schema}}.jobs j
    WHERE @p_entity_code = 4 /* EntityKind.Job */ AND j.job_id = @p_lookup_id
)
SELECT CASE WHEN @p_include_total IS NOT NULL THEN (
    SELECT COUNT(*)
    FROM target x
    INNER JOIN {{schema}}.tags tg ON tg.entity_code = @p_entity_code AND tg.entity_id = x.entity_id
) END;
