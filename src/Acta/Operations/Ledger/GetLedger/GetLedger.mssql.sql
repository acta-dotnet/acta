-- A plain committed read (docs/sql-internals.md, "Ledger lock").
SELECT
    l.ledger_ref,
    l.ledger_name,
    l.ledger_aliases,
    l.display_name,
    l.description,
    l.created_at_utc
FROM {{schema}}.ledgers l;
