WITH target AS (
    SELECT oid
    FROM pg_class
    WHERE
        oid = to_regclass('{{table_ref}}')
        AND relkind IN ('r', 'p')
)
SELECT
    EXISTS (SELECT 1 FROM target) AS table_exists,
    (
        SELECT COUNT(DISTINCT ic.relname) = 3
        FROM target t
        INNER JOIN pg_index i ON i.indrelid = t.oid
        INNER JOIN pg_class ic ON ic.oid = i.indexrelid
        WHERE
            i.indisvalid
            AND ic.relname IN ('ix_{{table}}_due', 'ix_{{table}}_claims', 'ix_{{table}}_lane')
    ) AS is_complete;
