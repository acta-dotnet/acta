SELECT
    d.definition_name,
    d.manifest
FROM json_array_elements_text(@p_definition_names::json) AS n (definition_name)
INNER JOIN {{schema}}.definitions d
    ON d.namespace_id = @p_namespace_id AND d.definition_name = n.definition_name;
