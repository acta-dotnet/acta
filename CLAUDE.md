# Working on Acta

Acta is a durable job engine for .NET: jobs, schedules, steps, waits, and alerts are rows in the application's own SQL database. This file covers working on the repo. Consumers of Acta: read [llms.txt](./llms.txt). Setup and workflows: [CONTRIBUTING.md](./CONTRIBUTING.md).

## Verify

- Fast gate, no Docker: `dotnet test tests/Acta.Tests`. Full matrix needs Docker; see CONTRIBUTING.md.
- Generated files are drift-checked; never hand-edit them. A stale contract test names its own regeneration command. Full artifact table: CONTRIBUTING.md, "Generated files".
- Before any push, or at minimum before opening a PR, run the pre-PR sequence from CONTRIBUTING.md locally - at least `dotnet csharpier check .`, `dotnet run --project tools/Acta.Emit -- check`, and the fast test gate.

## Style

- Dashboard UI and UX follow [src/Acta.Dashboard/DESIGN.md](./src/Acta.Dashboard/DESIGN.md). Read it before changing dashboard screens or shared components, and update the specification alongside adopted design changes.
- C# conventions (mechanically enforced): prefer `sealed` on every concrete leaf class/record (`TypeSealingTests`), vertical slices only under `Operations/<Group>/<Operation>/` with zero horizontal catch-all folders (`Services/`, `Repositories/`, `Managers/`, `Helpers/`, `Utils/`, `Common/` in `Acta`/`Acta.AspNetCore`), trailing `CancellationToken ct` on public APIs (`CancellationTokenConventionTests`), alphabetically sorted `[JsonSerializable]` (`JsonContextOrderingTests`), zero `[SuppressMessage]` / `#pragma warning disable` / `unsafe` in `src/` (`SuppressionPolicyTests`).
- Comments: one-home-per-fact convention in CONTRIBUTING.md, "C# comment style" (`///` XML docs on declarations, never `//`, ASCII-only, no internal `<remarks>`, no stale markers or history narration). Enforced across all `src/` projects by `CommentStyleTests`.
- Tests: before writing or changing one, read CONTRIBUTING.md, "Tests that run in parallel" and "Tests and time". An identifier comes from `Unique(...)` or from the database.
- SQL & Schema: CONTRIBUTING.md, "SQL style" (entity columns ordered by section with trailing `created_at_utc, modified_at_utc, version` aside from documented `EventEntity`/`JobStateEntity`/`CalendarEntity` exceptions, canonical `COLLATE Latin1_General_100_BIN2_UTF8` on SQL Server `CaseExact` table variables, and `OPTION (FORCE ORDER, LOOP JOIN)` on SQL Server `jobs_state -> jobs` locking reads). Naming: CONTRIBUTING.md, "Naming conventions".
- Layout: CONTRIBUTING.md, "Source layout". Architecture tests allow no known violations; fix the code, never loosen the test.
- Git hygiene: linear history (zero merge commits) with Chris Beams commit messages (capitalized imperative subject <= 50 chars without trailing period or prefix, blank line, body wrapped at <= 72 chars explaining what and why).

## Working agreements

- Decision questions go through AskUserQuestion, only at real forks: the answer changes what gets built and the repo cannot answer it. One decision at a time, recommendation first. Most tasks need zero questions.
- A free-text "Other" answer is the answer; do not re-ask.
- Process skills (brainstorming, TDD, orchestration) run only on request. Taste skills (design, review, writing) run when the task calls for them.

## Gotchas

- SQL views have zero runtime callers by design; they are the published operator contract, not dead code.
- Persisted vocabulary is frozen at 1.0: "execution" is an attempt (execution_number), "run" is a scheduled instant (next_run_at_utc).
- Tests address jobs by JobRef, which exists before the row does. Numeric ids are the debug path.
