# Acta Verify

Acta's benchmark and conformance standard.
Each scenario is a written file that states its question, its workload, its topology, the rate it starts at and its target; Verify checks every trial's ledger against the certification checks, and writes an evidence bundle whose report answers first: did it pass, and how fast.

The two answers are separate.
PASS means Acta was correct: every accepted job reconciled, every fault recovered, every ledger check held.
How fast is a number of the machine the run names, and no speed fails a run, so a laptop and a server that are both correct both pass, each with its own rates.
One number that is not a speed can fail a run: how much a trial of the `endurance` scenario adds to its database's dead rows or log, against a limit the scenario writes.

## Running

```powershell
dotnet run -c Release --project tools/Acta.Verify -- quick --db sqlite
dotnet run -c Release --project tools/Acta.Verify -- check --db pg
dotnet run -c Release --project tools/Acta.Verify -- certify --db all
dotnet run -c Release --project tools/Acta.Verify -- release --db all
dotnet run -c Release --project tools/Acta.Verify -- run throughput --db pg
```

- Running with no arguments prints help; `list` prints every scenario's title and question.
- `--db` takes `pg`, `mssql`, `sqlite`, `cockroach`, `yugabyte`, `cockroach-cluster`, `yugabyte-cluster`, a comma-separated list of them, or `all` (the default, which runs `pg`, `mssql`, `sqlite` in that order, fastest first).
- `--scenario NAME` narrows a suite; `run NAME...` runs named scenarios with the release suite's timings unless `--suite` says otherwise.
  A narrowed run establishes only its own scope.
- `--dry-run` prints about how many trials and jobs each scenario takes per database and an estimated time, from the newest bundle under `--output` where it ran the scenario, and stops.
- `--use-compose-servers` runs PostgreSQL and SQL Server on the `acta-dev` Compose services instead of owned containers.
- `ACTA_VERIFY_PG`, an environment variable, runs `pg` on a PostgreSQL server of your own instead, with no Docker on the machine; "Databases and resources" says how.

| Suite | What it is for | Ladders that climb | Windows |
|---|---|---|---|
| `quick` | a few minutes on one database while changing code | none | 3 s |
| `check` | every scenario, briefly | none | 10 s |
| `ab` | two worktrees against each other | all | 10 s |
| `certify` | what a tag waits for: every correctness and fault scenario, and chaos | none | none |
| `release` | the benchmark round: every scenario, those of `certify` included | the headlines | 60 s, then a headline's 120 s confirmation |

- `certify` on all three databases is what a tag waits for, and `release` on all three is the benchmark round, which runs unattended and holds up no tag ([Releasing](../../CONTRIBUTING.md#releasing)).
  Performance runs one database at a time on a quiet box; correctness and faults then run on every database at once; chaos, which saturates its server with a fleet, runs one server at a time last, with SQLite's beside them.
- A run that stops, by a crash or a cancel, resumes when the same command runs again with the same `--output`.
  A run is made of units, one phase on one database: a unit that finished keeps its results, and the others run again from their start.
  The report records each resume.
  To start over instead, use another `--output`.

## Scenario files

- `Scenarios/<group>/<name>.json` holds one scenario; the file name is its name, and the groups are `performance`, `correctness`, `faults` and `chaos`.
- Every file writes a `title`, a one-sentence `question`, and the `runner` that executes it: `rate-ladder`, `drain`, `overload`, `verify`, or a bespoke correctness runner such as `fault`, `race` or `chaos`.
- A file may write `work` (the job shapes its arrivals take in turn), `workers`, `executors`, `namespaces`, `calls`, `jobs_per_call`, `rates`, `jobs`, `seconds`, `p99_ms`, `lanes`, `lane`, `concurrency_key`, `admission_only`, `headline`, runner `settings`, and `skip` reasons.
- `workers`, `namespaces`, `calls`, `rates`, `jobs`, `skip` and a setting may hold one value or one per database; a database a ladder writes no rate for, or a drain no cohort for, does not run it.
- A ladder and an overload write one rate a database: the one to start at, not one to reach.
- Loading is strict: a field or setting the named runner does not read, or a runner that does not exist, fails the plan, and a field written as `null` is unwritten.
- `Suites/<name>.json` lists scenarios in order with the suite's timings, its confirmation window, which ladders climb (`none`, `headlines` or `all`) and its fault repetitions, and replaces named fields of named scenarios through `overrides` (`"settings.background"` replaces one setting).

## What a run checks

- **Ledger:** once a trial is over, its schema is checked against `Certification/certify.sql`.
  A row a check returns is a safety failure naming the check, with the two exceptions the file marks: the inverted check must return rows, which show the fault landed in the cases that kill a busy worker, and a measured check reports its row and never fails.
  Each trial's checks are kept in `histories/<trial>-ledger.json`.
- **Rate ladders:**
  - Arrivals are open-loop: a dispatcher thread hands each scheduled arrival to the enqueue calls the scenario allows, never drops one, and records a pickup more than 100 ms late as harness lateness.
  - A stream to one worker in one namespace runs that worker in the controller's own host, as a single Acta host does: each enqueue wakes it in process, and it shares the controller's heap, thread pool and enqueue pool.
    Every other worker runs as a process that claims again while its claims return jobs and, after an empty claim, waits up to the 1 s safety poll.
  - A rate holds when every arrival reached an outcome and none was refused, the backlog trend stayed within 1% of the rate (or one job over the window), p99 stayed within the target, at most 0.1% of arrivals were picked up late, and every job reconciled.
    These are the rc.6 criteria.
  - A ladder finds a rate this machine holds.
    It starts at the written rate.
    While nothing holds it goes down, below what the last trial completed.
    Where the suite climbs it, it also goes up while everything holds, and then halves the gap between the highest rate held and the lowest missed until they are one step, about 5%, apart.
  - A headline holds its rate again over the confirmation window, going down until one holds.
    A stall that comes once a minute can miss a 60 s window, so the confirmed rate is the one to quote.
  - A headline that held under half its written rate says the machine is slower than the one the rates were written on, and the ladders after it on that database start lower by as much.
  - A ladder may write a `storage_limit` for each database, as `endurance` does.
    A trial that held its rate then fails when its storage grew by more than the limit.
    A trial that missed its rate is not judged, and a ladder that held no rate leaves the run incomplete.
    - The figure is the dead rows in the trial's schema on PostgreSQL, the used log bytes on SQL Server, and the bytes of the `-wal` file on SQLite.
    - It is read after the checkpoint, before the first arrival, and again when the drain ends, and the growth between the two is judged.
      On PostgreSQL the growth is taken as a share of all rows at the drain's end.
    - A figure that could not be read, at either end, fails the trial and never counts as zero.
      On PostgreSQL that includes statistics that count fewer live rows than the trial completed jobs, since they were reset or never filled.
    - A figure that fell passes: a vacuum lowers the dead rows, and a truncation lowers the used log.
    - The report prints both readings, the growth and the limit, and on PostgreSQL the WAL bytes the server wrote per job, which are not judged.
    - The `check` suite writes limits of its own for `endurance`: its trials end before a vacuum has run, so on PostgreSQL its limit is every row, and the trial shows only that the figure is read and judged.
  - A ladder that holds nothing down to one job a second reports that.
    A trial that measured nothing (a worker that exited, a clock that stepped) leaves the ladder incomplete.
- **Overload:** the scenario first doubles its written rate until it misses, which shows what its workers complete at most.
  Then it offers a tenth of that, three times it for a sixth of the window, and the tenth again.
  The backlog must grow, and every job must still complete; how long the backlog took to fall back is a number.
- **Drains:** a cohort is enqueued before any worker starts; the report gives the steady rate on the database clock between 20% and 80% of the cohort, and the whole cohort's duration.
- **Chaos:** workers run the crash-recovery mix (stepped jobs with tenant notes, three rate meters, lanes, at-most-once charges, and an outbox relay) on the shipped lease timings, one worker is killed every few seconds for the chaos window, and the run then quiesces and reconciles every job.
  The file writes the jobs, workers, executors, window, step time and the busy kills with reclaim it requires.
  A charge works two steps, and the charges of one second come due together, so a fleet of few workers holds none in flight for part of every second: the file writes a longer time, `charge_ms`, for such a database, so that every kill lands while charges are in flight.
  For each lease sampled before a kill, Verify matches the job, execution and worker to exactly one recorded ending.
  A reclaim needs an orphan event and a later execution.
  A completion, retry or yield already on its way to the database can explain a sample without earning kill coverage.
  Verify also checks the earlier executions that the sample missed.
  The sum of `reclaimed_attempts`, `unsampled_orphans` and `system_orphans` must match the ledger's `orphaned_attempts`.
  Any unexplained attempt fails the case.
  A failed charge needs a `step-interrupted` job failure naming `effect`, an interrupted step and an orphan event for the attempt that started it.
  The case passes only when the producer staged its whole planned outbox cohort; a short one otherwise leaves it inconclusive, and the case records the count and the error that stopped it either way.
- **Correctness and faults:** a verification trial submits a dozen jobs of the scenario's work and reconciles each whole tree, children and checkpoints included; fault scenarios compress the heartbeat to 1 second so a killed worker's lease lapses inside their recovery bound, and repeat as the suite says.
  A trial's setup migrates and deploys without starting a worker, so no recovery pass is taken before the trial's own workers start.
- **Coverage:** every planned scenario owes its results on each database: a ladder run to its answer, the drain, every fault repetition, and the topology its file writes.
  A missing result is a reconcile row, so a run never passes by omission.
- **Liveness:** a wait fails only past a deadline that grows with the outstanding jobs, the lease a kill leaves to lapse, and a slow measured drain.
  A drain keeps waiting past it while completions keep landing, and fails once none lands for the stall window or the ceiling passes.

## Measurement standard

Every trial follows these rules.

1. **Time on the database clock.**
   A completion is the instant the database stamped when the job turned terminal (`jobs_state.modified_at_utc`, or `steps.modified_at_utc` for a step).
   The stamp is mapped onto the controller's stopwatch by the shortest of nine clock round trips at trial start; a pairing after the window that moved beyond 50 ms plus the round trips voids the trial.
2. **No job data held in memory.**
   An input is rebuilt from its arrival index when it is enqueued and again when its row is verified; each arrival keeps one outcome byte and its job id, and verification streams the rows a page at a time.
3. **Nothing written to disk during a window.**
   Samples, histograms and outcomes stay in bounded memory, and the bundle refuses a write while a window is open; the trial's evidence is written once after its drain.
4. **A quiet database.**
   Before each measured window PostgreSQL and SQL Server checkpoint, and a trial that passed, or missed only its rate, drops its schema once its result is recorded, so later trials run on a database holding their own rows.
   A failure keeps its schema.
5. **Calls and connections from the scenario.**
   On PostgreSQL and SQL Server the enqueue client has its own pool of the scenario's calls plus 16; the observer reads on another; a worker in the controller's host adds 64 to the enqueue pool; worker processes keep the driver's defaults.
   The owned PostgreSQL server allows the largest planned fleet on the driver's pool plus the controller, and every trial records its peak connections.
6. **Workers run on the performance cores.**
   On a hybrid CPU under Windows, owned worker processes are pinned to the logical processors of the highest efficiency class (`measurement.pin_workers_to_performance_cores` in `Protocol/verify.json`); `environment.json` records the topology and whether the pin applied.
7. **A clean box.**
   A run refuses to start while another Acta process or an owned container is alive, naming each.

## Commands

```powershell
acta-verify release --db all --output ./artifacts/verify
acta-verify release --db all --dry-run
acta-verify quick --db sqlite --scenario signal-after-wait
acta-verify run throughput drain --db pg --suite release
acta-verify replay ./artifacts/verify/<run-id>/resolved-plan.json
acta-verify report ./artifacts/verify/<run-id>
acta-verify compare ./artifacts/verify/<before> ./artifacts/verify/<after>
acta-verify publish ./artifacts/verify/<run-id> [--rerun ./artifacts/verify/<rerun-id>]... --to docs/reference/benchmark.md
acta-verify cleanup [--yes]
acta-verify list
acta-verify learn
```

- `replay` reruns a frozen plan and refuses one this build would not plan the same way.
- `report` rebuilds a bundle's report.
  It finalizes an interrupted run as ABORTED, never PASS, and refuses an active run.
  A finished bundle is validated first: its checksums, its plan's hash, and that a PASS covers the whole scope it claims.
- `compare` writes compare.md into the after bundle and prints it.
  It compares a scenario on a database only when both runs ran it there with the same resolved settings and suite timing, and lists every other pair as not compared, with the reason; a different seed, measurement version, machine or durability setting compares nothing.
  The runtime counts by its major release, so a patch of the same .NET release is the same machine.
  - Correctness: the scenarios that no longer pass, those that pass now, and how many passed both times.
  - Performance: a ladder's highest rate held, a confirmation's or a drain's completed jobs per second, and p99 at the highest rate both held.
    A change beyond 10% is faster or slower, and a rate held only before is slower.
    The rate a climbing ladder starts at is not one of its settings, so changing it leaves the runs comparable.
  - It exits 1 when a scenario no longer passes or is slower, 0 when none is, and 2 when nothing compared.
- `publish` renders a bundle's report into the file named and, beside a `docs/` folder, the site's `site/benchmark.html` with the header and footer the site's pages share; a test keeps the two equal.
  Each `--rerun` adds a bundle that ran the whole suite again on some of the run's databases and passed there, and its results stand for the run's on them.
  Normal runs never touch tracked documentation, and no command uploads results.
- `cleanup` lists the containers labelled `acta.verify.owner` and the `b_` databases carrying the ownership marker.
  With `--yes` it removes them, but refuses while another Acta Verify process runs.
  With `ACTA_VERIFY_PG` set it lists that server's databases in place of the Compose PostgreSQL's, and on a machine with no Docker engine those alone.
- `learn` builds `learn/Learn.slnx` in Release and runs the program of each how-to outside `800-testing` in turn, in a fresh folder under `artifacts/learn/<run-id>/` that is its working and temp directory.
  A how-to passes when its output shows every line `learn/runs.json` awaits for it and it then exits 0 or is still running 5 s later, when it is stopped; exit code 0 alone never passes it, and a how-to the file gives a `skip` reason is not run.
  `result.md` holds each how-to's verdict; the command exits 0 when every how-to that ran passed, 1 when one failed, and 3 when the build failed, the file is invalid, or a how-to has no entry.

## Databases and resources

- **SQLite:** each trial gets a fresh file.
- **PostgreSQL, SQL Server, CockroachDB, and YugabyteDB:**
  - A run starts its own loopback-bound container (or three-node cluster on a labelled Docker bridge network for `cockroach-cluster` and `yugabyte-cluster`, splitting the cap evenly across members) with random credentials (insecure local mode on CockroachDB; default local `yugabyte` credentials on YugabyteDB) and an ownership label, and creates a fresh `b_` database in it.
  - The container's memory cap is 2/3 of the Docker VM's memory, at most 32 GB; a run refuses to start below 8 GB.
    Server containers of the correctness phase run side by side and split that cap.
    `Protocol/verify.json` (`provisioning.owned_server`) holds the server settings sized from it.
  - After setup the run reads the effective server settings back; any difference from what it requested is a harness error before any scenario runs.
    `environment.json` and the report record the Docker VM, the cap, and the readback.
  - Database-crash scenarios always use their own container.
- **A PostgreSQL server of your own:** set `ACTA_VERIFY_PG` to its administration connection string, a login that may create databases, and `pg` runs there.
  The machine needs no Docker engine.
  - Each unit creates a database of its own carrying the ownership marker and drops it when its scenarios all pass.
    Nothing else on the server is touched, and the server is never stopped.
  - No setting is requested.
    The run reads the server's settings and records them with its host, and with the line in `ACTA_VERIFY_PG_DESCRIPTION` when that is set, which the report prints in the host's place.
    `fsync`, `full_page_writes` and `synchronous_commit` must still read `on`, or the verdict is inconclusive.
  - The connection string is written nowhere: not into the bundle, the plan or the console.
    Prefer `SSL Mode=VerifyFull` with the server's root certificate.
  - `database-crash` does not run there, and the plan carries the reason.
    `database-disconnect` cuts connections at a loopback relay; the server's certificate names the server and not loopback, so a `VerifyFull` connection verifies the chain alone through the relay.
  - A login that may not run `CHECKPOINT` leaves each measured window unflushed, and the trial's `checkpoint_before_window` reads 0.
  - A plan made with the variable set runs `pg` there, and a replay of it needs the variable again.
  - [aws/](aws/README.md) holds the CloudFormation templates and a runbook that rent such a server, RDS for PostgreSQL, and a box to run from, for a few hours.
- **Never touched:** existing databases are never reset, and shared containers are never stopped or restarted.
- **After a run:** a unit whose scenarios all pass removes its container, or drops its database on the Compose services or on a server of your own.
  Any other outcome keeps it for investigation, and `cleanup` removes it later.
- **SQL Server licence:** its containers set `ACCEPT_EULA=Y`, as the repository's Compose file does.
- **Builds:** `dotnet run` and `dotnet build` produce a managed build; `dotnet publish` compiles natively for PostgreSQL and SQLite, and SQL Server needs the managed build.
  Reports record which build the controller and workers ran.

## Evidence and exit codes

- **The bundle:** each run writes `artifacts/verify/<run-id>/`.
  It holds `result.json`, the Markdown and offline HTML reports, the frozen plan, the environment, the checks, the fault and resource journals, the histograms, the per-trial aggregates, the per-job rows of any trial that did not pass, and `checksums.sha256`.
  Raw database state under `repro/state/` is outside the checksums.
- **The report** answers first: the verdict and one line on the run, a verdict table per database (correctness, chaos, the ledger checks, and one row per headline), and the claim line a release may quote.
  Then the drains side by side, by namespaces and workers; each measured scenario's question, setup and rates, with every miss in words; the correctness grid; what did not pass, one sentence each; and how the run was made, with the drives' Windows counters before, through and after it.
  Status words are PASS, FAIL and INCOMPLETE; raw codes stay in the JSON.
- **The evidence budget:** a passing run's bundle, everything outside `repro/state/`, stays under `output.passing_bundle_budget_mb`.
  A passing run over it prints the overrun, writes `logs/evidence-budget.txt`, and ends INCOMPLETE with a harness error.
- **The external effect service:** it runs outside the workers with its own SQLite store, so idempotent effects are attributed to it, not to the engine.
- **Exit codes:**
  - 1: a contract failure, or storage that grew past its limit or could not be judged.
    It outranks every other outcome.
  - 130: an interruption.
  - 3: a harness or setup error.
  - 2: incomplete evidence.
  - 0: the requested scope passed.

## Protocol

- `Scenarios/` and `Suites/` are the written standard; `Protocol/verify.json` holds the harness constants code reads and `measurement_version`, which changes whenever a measurement rule or boundary does.
- A plan's hash covers all of them, and a replayed plan must equal what this build would resolve.
