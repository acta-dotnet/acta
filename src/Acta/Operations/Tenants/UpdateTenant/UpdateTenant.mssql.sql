SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @entry_trancount INT = @@TRANCOUNT;
DECLARE @now DATETIME2(7) = SYSUTCDATETIME();
DECLARE @tenant_id INT, @version BIGINT, @applied BIT = 0;

BEGIN TRY
    IF @entry_trancount = 0
        BEGIN TRANSACTION;

    SELECT @tenant_id = t.tenant_id, @version = t.version
    FROM {{schema}}.tenants t WITH (UPDLOCK, ROWLOCK)
    WHERE t.tenant_name = @p_tenant_name;

    -- The tenant's row is updated and audited only at the expected version.
    IF @tenant_id IS NOT NULL AND @version = @p_expected_version
    BEGIN
        UPDATE {{schema}}.tenants
        SET display_name = @p_display_name, description = @p_description, modified_at_utc = @now, version = version + 1
        WHERE tenant_id = @tenant_id;
        SET @version = @version + 1;
        SET @applied = 1;

        -- The audit row belongs to the sys namespace the baseline seeds (id 1) and names the tenant.
        INSERT INTO {{schema}}.events (
            event_code, created_at_utc, namespace_id,
            entity_code, entity_id,
            event_message, actor, details_format_id, details
        )
        VALUES (
            46 /* EventCode.TenantUpdated */, @now, 1,
            6 /* EntityKind.Tenant */, @tenant_id,
            @p_event_message, @p_actor, @p_details_format_id, @p_details
        );
    END;

    SELECT
        CAST(
            CASE
                WHEN @tenant_id IS NULL THEN 2 /* ControlAction.NotFound */
                WHEN @applied = 1 THEN 1 /* ControlAction.Applied */
                ELSE 5 /* ControlAction.VersionConflict */
            END AS SMALLINT
        ) AS action,
        @version AS version;

    IF @entry_trancount = 0
        COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF @entry_trancount = 0 AND XACT_STATE() <> 0
        ROLLBACK TRANSACTION;
    THROW;
END CATCH;
