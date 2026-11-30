SELECT
    CASE WHEN OBJECT_ID(N'{{table_ref}}', N'U') IS NULL THEN 0 ELSE 1 END AS table_exists,
    CASE
        WHEN OBJECT_ID(N'{{table_ref}}', N'U') IS NOT NULL
            AND (
                SELECT COUNT(*)
                FROM sys.indexes
                WHERE
                    object_id = OBJECT_ID(N'{{table_ref}}', N'U')
                    AND is_disabled = 0
                    AND is_hypothetical = 0
                    AND name IN (N'ix_{{table}}_due', N'ix_{{table}}_claims', N'ix_{{table}}_lane')
            ) = 3
            AND EXISTS (
                SELECT 1
                FROM sys.tables
                WHERE
                    object_id = OBJECT_ID(N'{{table_ref}}', N'U')
                    AND lock_escalation_desc = N'DISABLE'
            )
        THEN 1
        ELSE 0
    END AS is_complete;
