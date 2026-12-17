SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @entry_trancount INT = @@TRANCOUNT;
DECLARE @entity_id BIGINT;
DECLARE @items TABLE (tag_name VARCHAR(128) COLLATE Latin1_General_100_BIN2_UTF8 NOT NULL PRIMARY KEY, tag_value NVARCHAR(128) NULL, tag_value_search NVARCHAR(128) NULL);

INSERT INTO @items (tag_name, tag_value, tag_value_search)
SELECT tag_name, tag_value, tag_value_search
FROM OPENJSON (@p_items_json) WITH (
    tag_name VARCHAR(128) '$.tag_name',
    tag_value NVARCHAR(128) '$.tag_value',
    tag_value_search NVARCHAR(128) '$.tag_value_search'
);

BEGIN TRY
    IF @entry_trancount = 0
        BEGIN TRANSACTION;

    -- The target row is locked first, so tag writes on one target run one at a time. The lock hands the target's id
    -- on rather than a later statement reading it again, since a tenant or namespace the lock did not find may be
    -- created in between.
    IF @p_entity_code = 6 /* EntityKind.Tenant */
        SELECT @entity_id = CONVERT(BIGINT, t.tenant_id)
        FROM {{schema}}.tenants t WITH (UPDLOCK, ROWLOCK)
        WHERE t.tenant_name = @p_lookup_name;
    ELSE IF @p_entity_code = 5 /* EntityKind.Namespace */
        SELECT @entity_id = CONVERT(BIGINT, n.namespace_id)
        FROM {{schema}}.namespaces n WITH (UPDLOCK, ROWLOCK)
        WHERE n.namespace_name = @p_lookup_name;
    ELSE IF @p_entity_code = 3 /* EntityKind.Definition */
        SELECT @entity_id = CONVERT(BIGINT, d.definition_id)
        FROM {{schema}}.definitions d WITH (UPDLOCK, ROWLOCK)
        WHERE d.definition_id = @p_lookup_id;
    ELSE IF @p_entity_code = 4 /* EntityKind.Job */
        SELECT @entity_id = CONVERT(BIGINT, j.job_id)
        FROM {{schema}}.jobs j WITH (UPDLOCK, ROWLOCK)
        WHERE j.job_id = @p_lookup_id;

    IF @entity_id IS NOT NULL
    BEGIN
        DELETE FROM {{schema}}.tags WHERE entity_code = @p_entity_code AND entity_id = @entity_id;

        INSERT INTO {{schema}}.tags (entity_code, entity_id, tag_name, tag_value, tag_value_search)
        SELECT @p_entity_code, @entity_id, tag_name, tag_value, tag_value_search
        FROM @items;
    END;

    SELECT
        CAST(CASE WHEN @entity_id IS NULL THEN 2 /* ControlAction.NotFound */ ELSE 1 /* ControlAction.Applied */ END AS TINYINT) AS action;

    IF @entry_trancount = 0
        COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF @entry_trancount = 0 AND XACT_STATE() <> 0
        ROLLBACK TRANSACTION;
    THROW;
END CATCH;
