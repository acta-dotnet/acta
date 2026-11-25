-- A CROSS JOIN keeps the names the outer loop, which SQLite never reorders, so each name seeks the namespace's index.
SELECT
    d.definition_name,
    d.manifest
FROM json_each(@p_definition_names) n
CROSS JOIN {{schema}}.definitions d
WHERE
    d.namespace_id = @p_namespace_id
    AND d.definition_name = n.value;
