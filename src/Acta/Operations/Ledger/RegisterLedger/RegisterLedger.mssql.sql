SET NOCOUNT ON;
SET XACT_ABORT ON;

-- Runs in the deploy's transaction; a deploy that found no row holds the ledger lock (docs/sql-internals.md, "Ledger lock").
INSERT INTO {{schema}}.ledgers (ledger_ref, ledger_name)
SELECT @p_ledger_ref, @p_ledger_name
WHERE NOT EXISTS (SELECT 1 FROM {{schema}}.ledgers);

-- The name is written once, from null.
UPDATE {{schema}}.ledgers
SET ledger_name = @p_ledger_name
WHERE
    ledger_name IS NULL
    AND @p_ledger_name IS NOT NULL;

SELECT
    l.ledger_ref,
    l.ledger_name,
    l.ledger_aliases,
    l.display_name,
    l.description,
    l.created_at_utc
FROM {{schema}}.ledgers l;
