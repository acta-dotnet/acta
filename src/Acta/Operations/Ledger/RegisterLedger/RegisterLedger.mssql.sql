SET NOCOUNT ON;
SET XACT_ABORT ON;

-- Runs in the deploy's transaction, which holds the ledger lock (docs/sql-internals.md, "Ledger lock").
INSERT INTO {{schema}}.ledgers (ledger_name)
SELECT @p_ledger_name
WHERE NOT EXISTS (SELECT 1 FROM {{schema}}.ledgers);

-- The name is written once, from null. A display name or a description the host configures is written over the row's.
UPDATE {{schema}}.ledgers
SET
    ledger_name = COALESCE(ledger_name, @p_ledger_name),
    display_name = COALESCE(@p_display_name, display_name),
    description = COALESCE(@p_description, description)
WHERE
    (ledger_name IS NULL AND @p_ledger_name IS NOT NULL)
    OR @p_display_name IS NOT NULL
    OR @p_description IS NOT NULL;

SELECT
    l.ledger_name,
    l.display_name,
    l.description
FROM {{schema}}.ledgers l;
