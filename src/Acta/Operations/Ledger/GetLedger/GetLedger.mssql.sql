-- A plain committed read (docs/sql-internals.md, "Ledger lock").
SELECT TOP (1)
    l.ledger_ref,
    l.ledger_name,
    l.ledger_aliases,
    l.display_name,
    l.description,
    l.created_at_utc
FROM {{schema}}.ledgers l
ORDER BY l.ledger_id DESC;
