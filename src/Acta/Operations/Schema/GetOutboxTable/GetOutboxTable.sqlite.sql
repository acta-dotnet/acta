SELECT
    EXISTS (
        SELECT 1
        FROM main.sqlite_master
        WHERE
            type = 'table'
            AND name = '{{table}}' COLLATE NOCASE
    ) AS table_exists,
    (
        SELECT COUNT(DISTINCT lower(name)) = 4
        FROM main.sqlite_master
        WHERE
            type = 'index'
            AND tbl_name = '{{table}}' COLLATE NOCASE
            AND lower(name) IN (
                lower('ux_{{table}}_job_ref'),
                lower('ix_{{table}}_due'),
                lower('ix_{{table}}_claims'),
                lower('ix_{{table}}_lane')
            )
    ) AS is_complete;
