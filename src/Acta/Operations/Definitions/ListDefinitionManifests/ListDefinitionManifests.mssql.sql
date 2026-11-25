-- Every read of definitions seeks the namespace's names (docs/sql-internals.md, "Locking reads seek").
SELECT
    d.definition_name,
    d.manifest
FROM OPENJSON (@p_definition_names) AS n
INNER JOIN {{schema}}.definitions d WITH (FORCESEEK (ux_definitions_namespace_name (namespace_id, definition_name)))
    ON d.namespace_id = @p_namespace_id AND d.definition_name = CAST(n.[value] AS VARCHAR(128));
