SELECT
    jd.input_type_name,
    jd.input_format_id,
    jd.input_format_name,
    jd.input_template_json
FROM {{schema}}.definitions jd
INNER JOIN {{schema}}.namespaces ns ON ns.namespace_id = jd.namespace_id
WHERE
    ns.namespace_name = @p_namespace_name
    AND jd.definition_name = @p_definition_name;
