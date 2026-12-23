# Working on Acta

Acta is a durable job engine for .NET: jobs, schedules, steps, waits, and alerts are rows in the application's own SQL database. This file covers working on the repo. Consumers of Acta: read [site/llms.txt](./site/llms.txt). Setup and workflows: [CONTRIBUTING.md](./CONTRIBUTING.md).

## Verify

- Fast gate, no Docker: `dotnet test tests/Acta.Tests`. Full matrix needs Docker; see CONTRIBUTING.md.
- Generated files are drift-checked; never hand-edit them. A stale contract test names its own regeneration command. Full artifact table: CONTRIBUTING.md, "Generated files".
- Before any push, or at minimum before opening a PR, run the pre-PR sequence from CONTRIBUTING.md locally - at least `dotnet csharpier check .`, `dotnet run --project tools/Acta.Emit -- check`, and the fast test gate.

## Style

- Dashboard UI and UX follow [src/Acta.Dashboard/DESIGN.md](./src/Acta.Dashboard/DESIGN.md). Read it before changing dashboard screens or shared components, and update the specification alongside adopted design changes.
- Comments: one-home-per-fact convention in CONTRIBUTING.md, "C# comment style". Enforced by `CommentStyleTests`.
- Markdown: one sentence per line, no width limit. CONTRIBUTING.md, "Markdown style".
- Tests: before writing or changing one, read CONTRIBUTING.md, "Tests that run in parallel" and "Tests and time". An identifier comes from `Unique(...)` or from the database.
- SQL: CONTRIBUTING.md, "SQL style". An operation's three dialect files are read and changed together: open all three before editing one, and keep their comments the same. Naming: CONTRIBUTING.md, "Naming conventions".
- Protocol: a change to what a claim, heartbeat, reclaim, completion, wait, signal or step call reads, locks, writes or answers is modelled first. [tests/TlaModels/README.md](./tests/TlaModels/README.md), "Keeping the models and the engine in step".
- Layout: CONTRIBUTING.md, "Source layout". Architecture tests allow no known violations; fix the code, never loosen the test.

## Working agreements

- Decision questions go through AskUserQuestion, only at real forks: the answer changes what gets built and the repo cannot answer it. One decision at a time, recommendation first. Most tasks need zero questions.
- A free-text "Other" answer is the answer; do not re-ask.
- Process skills (brainstorming, TDD, orchestration) run only on request. Taste skills (design, review, writing) run when the task calls for them.

## Gotchas

- SQL views have zero runtime callers by design; they are the published operator contract, not dead code.
- Persisted vocabulary is frozen at 1.0: "execution" is an attempt (execution_number), "run" is a scheduled instant (next_run_at_utc).
- Tests address jobs by JobRef, which exists before the row does. Numeric ids are the debug path.
