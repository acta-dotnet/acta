-- A plain committed read (docs/sql-internals.md, "Ledger lock").
SELECT
    l.ledger_name,
    l.display_name,
    l.description
FROM {{schema}}.ledgers l;
