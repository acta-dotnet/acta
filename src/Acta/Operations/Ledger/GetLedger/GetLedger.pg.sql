SELECT
    l.ledger_name,
    l.display_name,
    l.description
FROM {{schema}}.ledgers l;
