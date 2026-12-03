-- Fabricated delta for the migration-chain tests: independent of the baseline's tables so the resume
-- scenario can apply it alone, guarded per statement like a real migration, self-stamping last.
-- It opens with a statement that returns rows, as a migration's PRAGMA or guard may: one row, then one for each gadget.
SELECT 1 UNION ALL SELECT abs(CAST(name AS INTEGER)) FROM {{schema}}.gadgets;

CREATE TABLE IF NOT EXISTS {{schema}}.widgets (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    gadget_name TEXT NOT NULL
) STRICT;

INSERT INTO {{schema}}.migrations (name)
VALUES ('M20260102000000_add_widgets')
ON CONFLICT (name) DO NOTHING;
