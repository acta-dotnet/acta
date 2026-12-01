-- Every read of definitions seeks the namespace's names (docs/sql-internals.md, "Locking reads seek").
SELECT
    jd.input_type_name,
    jd.input_format_id,
    jd.input_format_name,
    jd.input_template_json
FROM {{schema}}.definitions jd WITH (FORCESEEK (ux_definitions_namespace_name (namespace_id, definition_name)))
INNER JOIN {{schema}}.namespaces ns WITH (FORCESEEK (ux_namespaces_name (namespace_name))) ON ns.namespace_id = jd.namespace_id
WHERE
    ns.namespace_name = @p_namespace_name
    AND jd.definition_name = @p_definition_name;
