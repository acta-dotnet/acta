# TLA+ models of the lease, wait and step protocols

Three TLA+ specifications of how a job is claimed, kept, lost, completed, suspended and woken, and of how a step is started, run and recorded.
Each is written from the code and checked with TLC, which visits every state the model can reach inside its bounds, by every ordering of its steps, with lost answers, crashes, frozen processes and late requests among them.
TLC stops at the first violation it finds and prints the steps that lead to it.
A test checks the orderings its author thought of; a model run also reports the ones nobody thought of.

The PostgreSQL files (`*.pg.sql`) are the reference; "Dialects" says where another provider orders things differently.
Paths are relative to the repository root.

## Files

| File | What it is |
| --- | --- |
| `ActaLease.tla` | Leases, renewal, reclaim and completion of one job by one or two workers. |
| `ActaWait.tla` | Signal waits, child latches and sleeps against raises, deadlines, completion as Suspended and reclaim. |
| `ActaStep.tla` | One named step across attempts: start, body, record, commit and preload. |
| `ActaLease.safety.cfg`, `ActaLease.live.cfg`, `ActaWait.signal-length.cfg`, `ActaStep.ordinary.cfg` | The base configurations: a run's constants and the properties it checks. |
| `write-configurations.sh` | Writes every other configuration from a base one. |
| `expected.txt` | What TLC must report for each configuration. |
| `run.sh`, `run-all.sh` | Run one configuration, or all of them with a comparison against `expected.txt`. |

## Running

The scripts need Bash with `curl` and `sha256sum`, and Docker.
`run.sh` fetches TLC, the `tla2tools.jar` of the tlaplus release it names, checks the file against a pinned SHA-256, and runs it in a JRE container.

```bash
tests/TlaModels/run-all.sh               # every configuration
tests/TlaModels/run-all.sh ActaStep      # one model's configurations
tests/TlaModels/run.sh ActaLease.safety  # one configuration
```

- `run-all.sh` ends with `Every run reported what expected.txt says.`, or with the lines that differ and exit code 1.
- A run TLC did not finish, or a model or configuration that does not exist, ends either script with exit code 2; the message or the run's log says why, such as a model that does not parse.
- `run-all.sh` writes every configuration but the four bases afresh and removes any other from this folder, one made by hand included; `run.sh` runs a configuration as it lies there.
- The log of a run is `tests/TlaModels/logs/<configuration>.log`, with the counterexample when there is one.
- `run.sh` sets TLC's worker threads and its memory; a run does not belong beside a benchmark.
- Every configuration together takes about an hour on a development machine, most of it the lease model's liveness run and its run with three executions; the step model takes seconds.
- A run is stopped with `docker stop tla-run`, which ends `run-all.sh` too.
- `-deadlock` in `run.sh` turns TLC's deadlock check off: a bounded model ends in states with no next step by design.

A configuration's first line says what it is for, and its name says its kind:

- `<Model>.<name>`: a scenario, checked against every invariant of the model.
- `<Model>.<name>-live`: the same constants under fairness (`FairSpec`), checked against the temporal properties.
- `ActaLease.live`: the lease model's run under fairness, a base configuration with constants of its own, which "ActaLease properties" describes.
- `<Model>.<name>-overlap` and `-core`: a fault that lets two attempts run at once, checked against `NoOverlap` alone, and against what the database promises under the same fault.
- `<Model>.mut-<mutation>[-<property>]`: a configuration under a deliberate break, checked against one property when it is named.

## Keeping the models and the engine in step

Nothing ties a model to the code mechanically: a model is the code as someone read it.
The tie is a habit, and these are its rules.

1. The action maps below name the code each model action stands for.
   A change to one of those files is a change to hold against the model.
   A map names an operation's PostgreSQL file; the operation's other dialect files count with it.
   A file that moves or is renamed is renamed in its action map in the same commit.
2. Most such changes leave the model alone: a rename, a log line, a comment, a column the protocol does not read, a statement that reads, locks and writes the same rows in the same order.
   A change touches the model when it changes what a call reads, locks, writes or answers, the order of two calls, or what the worker does with an answer, an error or a timeout.
3. Then the model changes first.
   Change the action, run the model, and write the code once the run reports what was meant: an ordering mistake costs least here.
4. A new guard in the code gets a mutation: a value of `Mutation` that removes it, a line in `write-configurations.sh`, and a line in `expected.txt` saying what TLC must report.
   That is the property the removal breaks, or `no error` for a guard whose removal breaks nothing: such a guard is redundant or not modelled, and "Mutations" says which.
5. The model, its configurations, its action map, the tables below, `expected.txt` and the code land in one commit, after `run-all.sh` for the model that changed.
6. Before a tag, `run-all.sh` runs for every model when anything in this folder, or a file an action map names, changed since the previous tag.
   The run of every model happens at no other time: not for each commit and not in CI.
7. A protocol a release adds is modelled or goes under "Not modelled"; it is not left unsaid.

When a run differs from `expected.txt`:

- A violation nobody expected: read the counterexample in the log against the code before believing either.
  - The code does what the trace shows, and it is a defect: fix the code, and stage the trace as a test, since only a test checks the code itself.
  - The code does not do it: the model allows what the code does not.
    Fix the model and say in the commit what it had wrong.
  - The code does it and it is a documented limit: the configuration's line in `expected.txt` becomes the violation, and "Runs that must report a violation" says why.
- An expected violation that did not come: the change made the mutation harmless, or the model no longer reaches the state.
  There is no trace to read, so read the change against the counterexample the same configuration gives on the commit before.

What a run that passes is worth:

- A model that allows an ordering the code cannot produce can raise a false alarm, which costs one reading.
- A model that leaves out an ordering the code can produce hides whatever goes wrong in it, and no run shows that.
- Every run is bounded, as "Not modelled" lists.
  A pass lowers the risk of an ordering defect inside those bounds; it is no proof beyond them and no statement about the code.

## How a database call is modelled

- One statement, or one routine call that is one transaction, is one atomic action, taken at the instant it holds its row locks.
  Under read committed that is exact for every row the statement locks: `FOR UPDATE` and `FOR SHARE` hand back the row as last committed.
- What a transaction fixed before it had its locks is an earlier action: `now()`, which is the transaction's start, and the statement snapshot, which PostgreSQL reads every row it does not lock from (`docs/sql-internals.md`, "A read after a lock").
- In ActaLease a claim, a beat and a completion are each two actions: the database runs the call, and later the worker reads the answer.
  Between the two the answer can be lost, the worker can crash or freeze, and other calls run.
- The recovery pass there, and in ActaWait and ActaStep a wait, a sleep and a step call, are each one action with the reading of the answer, a lost answer being another outcome of it where the model has one: what the worker does with such an answer changes nothing another party reads.
- A request the database runs after its worker gave up on it, or died, is the fault `late`.
- Round trips the code makes one after another are separate actions with gaps between them, apart from the asks again inside one heartbeat, which are one action with its first ask.

## ActaLease

One job, workers `w1` and `w2` (or one worker with two executor slots), the recovery pass, heartbeats, and faults.

Time is relative and counted in ticks of the database clock.
`TTL` is the lease (`Advanced.LeaseTtl`) and `RUNWAY` the worker's own deadline for an attempt (`InFlightJob.LeaseRunway`).
A worker's deadline counts down on the worker's clock, which runs with the database clock except while the process is frozen with kind `stop`.
The row carries `st`, `exec`, `owner`, `lease`, `fc` (failure count) and `due`.

Faults, each chosen by the configuration: `crash` (the process dies), `pause` (the process is frozen, its clock keeps going), `stop` (frozen, clock stood still), `outage` (the database answers nothing for a while), `lose` (a call ran and its answer did not arrive), `late` (the database runs a request nobody waits for any more), `hbskip` (a renewal did not lock a held row), `ignorecancel` (a handler does not stop on its token).
`FaultBudget` bounds how many fault events one behaviour has; a skipped renewal is not counted, and `ignorecancel` is a setting of the whole run, not an event.

Where the model is looser or tighter than the code:

- Beats are not paced: a heartbeat may come at any time or stay away for any length, which covers the paced loop, its retries after an unanswered beat, and a call that hangs.
- A call's answer may take any length of time, so a slow claim or beat is covered.
  The worker counts an attempt's deadline from the request's start, and the database counts the lease from a later instant: a claim from its clock read under the claim lock, a renewal from its transaction's start.
  The model counts both from the instant the database ran the call, so its margin between the two, `TTL - RUNWAY`, is the least the code leaves.
  The worker arms its timer a moment after it works out what is left of the runway; the model takes that moment as none.
- A handler that honours its token ends within the tick in which it was cancelled.
  That stands for "it unwinds within `TTL - RUNWAY`"; a handler slower than that is the fault `ignorecancel`.
- A running process fires an attempt's deadline in the tick it comes due; one that does not is frozen, the fault `pause` or `stop`.
- `reclaim_stuck_jobs` reads its batch without locks and judges each row again under its lock in the same call; the two are one action, since a row that changed in between is left alone as a pass run at that instant would leave it.
  The mutation `reclaimNoRecheck` splits them.
- A claim or a beat that would change nothing is left out.
- While the database is down no call runs at all.

### ActaLease action map

| Action | Code |
| --- | --- |
| `ClaimExec` | `claim_jobs`, `src/Acta/Operations/Execution/ClaimJobs/ClaimJobs.routine.pg.sql`: the claim lock and `v_now`; the candidates, Ready or Suspended and due, `SKIP LOCKED`; the write to Executing with `execution_number + 1` and the lease `v_now + TTL`. Sent by `src/Acta/Engine/Worker/WorkerClaimer.cs`. |
| `ClaimRecv` | `WorkerClaimer.cs`: the runway less the time the claim took. `src/Acta/Engine/Worker/InFlightJob.cs`. |
| `ClaimFail`, `ClaimLate`, `ZClaimExec` | `WorkerClaimer.cs`: a claim that threw registers nothing. |
| `Start` | `src/Acta/Engine/Worker/WorkerExecutor.cs`: a claim whose token is already cancelled is handed back unrun. |
| `HandlerEnd` | `WorkerExecutor.cs`, and `src/Acta/Engine/Worker/HandlerInvocation.cs`, which turns the handler's end into a completion; the plan and its absolute failure count in `src/Acta/Engine/Worker/WorkerFinalizer.Command.cs`. |
| `TimerFire` | `InFlightJob.cs`: the attempt's own deadline. |
| `HbExec` | `extend_worker_leases`, `src/Acta/Operations/Workers/ExtendWorkerLeases/ExtendWorkerLeases.routine.pg.sql`: the expiry from `now()`; the worker row; the held rows, matched, locked with `SKIP LOCKED` and extended; the recovery pass, taken when due. Sent and paced by `src/Acta/Engine/Worker/WorkerHeartbeat.cs`. |
| `hbskip` | `extend_worker_leases` skips a held row another transaction has locked. `WorkerHeartbeat.cs`, `RenewSkippedAsync`, asks again within the beat, the last time with `src/Acta/Operations/Workers/ExtendJobLease/ExtendJobLease.pg.sql`, which waits for the row. The fault is a beat that renewed nothing after all of that. |
| `HbRecv` | `WorkerHeartbeat.cs`, `FeedLeases`: an attempt that is not live and not finalizing is cancelled; a renewed one moves its deadline, counted from the request's start. |
| `HbFail`, `HbLate`, `ZHbExec` | `WorkerHeartbeat.cs`: a beat whose renewal threw moves no deadline. |
| `CompleteExec` | `complete_executions`, `src/Acta/Operations/Execution/CompleteExecutions/CompleteExecutions.routine.pg.sql`: the compare-and-swap and the write, on the plain path and on the full one. Sent by `src/Acta/Engine/Worker/WorkerFinalizer.cs`. |
| `CompleteFail`, `CompleteLate`, `ZCompleteExec` | `WorkerFinalizer.cs`, `RepeatAsync`: the same write again until it is answered. |
| `CompleteRecv` | `WorkerFinalizer.cs`, `LandAsync`; the entry is removed. |
| `RecRun`, `RecRead`, `RecApply` | `reclaim_stuck_jobs`, `src/Acta/Operations/Execution/ReclaimStuckJobs/ReclaimStuckJobs.routine.pg.sql`: the batch read without locks; each row judged again under `FOR UPDATE OF r SKIP LOCKED`; charged, then Ready or Failed. `src/Acta/Engine/Recovery/RecoveryPass.cs`, taken by `WorkerHeartbeat.cs`. |
| `RecFail` | `WorkerHeartbeat.cs`: a pass that fails waits for the next due time. |
| `Tick`, `Crash`, `Freeze`, `Unfreeze`, `DbDown`, `DbBack` | The environment. |

### ActaLease properties

| Property | Says |
| --- | --- |
| `Fence` | A completion applied only while the row was Executing under that execution and that worker. |
| `EndOnce` | An execution leaves Executing at most once: by its completion or by a reclaim, never both. |
| `SucceededStays` | A job that reached Succeeded stays Succeeded. |
| `ChargeOnce` | One execution is charged at most one failure. |
| `CountExact` | On a row that is not Succeeded, the failure count is the number of charged executions, up to `MaxAttempts`. |
| `FailedMeansSpent` | A job is Failed only with its attempts spent. A handler that fails the job for good, which leaves the count alone, is not modelled. |
| `RunwayMargin` | An attempt whose token is not cancelled, on a running process, holds the row, and the lease outlasts the attempt's own deadline by `TTL - RUNWAY`. |
| `NoOverlap` | No two attempts have handler code in flight at once. |
| `RunningOwns` | A handler in flight belongs to the execution the row names. |
| `ReadyIsClaimed` | A Ready job below the model's execution bound leaves Ready (temporal, under fairness). |
| `DeadIsReclaimed` | A row held by a dead worker stops being held by it (temporal). |
| `UnheldIsReclaimed` | A row left Executing by a claim whose answer was lost is reclaimed (temporal). |
| `TypeOK` | The variables it names stay in range. |

The liveness run, `ActaLease.live`, has weak fairness on every action that is not a fault, a worker `w1` that is never crashed or frozen, the faults `crash`, `outage` and `lose`, and no symmetry.
It does not include `hbskip` or `late`.

## ActaWait

One job whose handler waits for a signal or a child's latch, with no bound, a length or an instant, or sleeps; an outside caller that raises; claims at the deadline; reclaims; the attempt's own completion as Suspended.
The clock is absolute, `0..MaxNow`.
An attempt is named by its execution number, and a lease that ran out is the flag `lapsed`; owners and leases are ActaLease's.

Every party locks the job's `jobs_state` row before the checkpoint's row, so two transactions on one job run one after the other; two waits, which only share the job's row, take their turns at the checkpoint's.
The two-step actions are the ones with something fixed before the lock:

- `RaiseBegin` then `RaiseApply`: `v_now` is the raise's transaction start, and the deadline test uses it.
- `CompBegin` then `CompSuspend`: the completion's statement snapshot; the awaited checkpoint is locked by the same statement, so it is read as committed at the lock, and the mutation `noCheckpointLock` reads it from the snapshot instead.
- `RecBegin` then `RecApply`: the reclaim's statement reads the checkpoint (`wait_resolved`) from its snapshot and does not lock it.
- With the fault `stale`, a wait or sleep call's `now()` is one tick old when it gets the row.

Faults: `crash`, `lose` (the answer of a claim, wait or sleep call), `lapse` (the lease runs out), `stale`, which is not counted against `FaultBudget`.

### ActaWait action map

| Action | Code |
| --- | --- |
| `Claim` | `claim_jobs`: a row that is Ready or Suspended with its next run due; the next run is left as it was. |
| `WaitCall` | `wait_job_signal`, `src/Acta/Operations/Signals/WaitJobSignal/WaitJobSignal.routine.pg.sql`: `v_now` and the arm's due; the fence, `FOR SHARE`; the checkpoint, `FOR UPDATE`; the insert; then Set continues, Expired times out, a Pending one past its due is expired under this execution, and an unbounded Pending one takes the caller's bound. Called from `src/Acta/Engine/Worker/Context/RuntimeJobContext.cs`. |
| `SleepCall` | `arm_or_consume_job_sleep_timer`, `src/Acta/Operations/Execution/ArmOrConsumeJobSleepTimer/ArmOrConsumeJobSleepTimer.routine.pg.sql`: the fence, `FOR UPDATE`; a Pending timer not yet due suspends; one that is due becomes Consumed, with the next run cleared; a Consumed one continues; with no timer, one is armed. A sleep already due when it is asked, and a second pending timer, which the routine refuses, are not modelled. Called from `RuntimeJobContext.cs`. |
| `CompBegin`, `CompSuspend` | `complete_executions`: no row lock up front for a row that only waits; the row and the awaited checkpoint, both locked; Ready now when the checkpoint is Set or absent, else Suspended on the checkpoint's due. |
| `CompSleep` | `complete_executions`: Ready at the timer's due. |
| `CompFinish`, `CompFail` | `complete_executions`; which of them an attempt's end is, `src/Acta/Engine/Worker/HandlerInvocation.cs`. A failed attempt is retried at once: the failure count and the backoff are ActaLease's. |
| `RecBegin`, `RecApply` | `reclaim_stuck_jobs`: `wait_resolved`, read without a lock; back to Suspended uncharged on the same deadline, else Ready now. The charge, and Failed once the attempts are spent, are ActaLease's. |
| `RaiseBegin`, `RaiseApply` | `raise_job_signal`, `src/Acta/Operations/Signals/RaiseJobSignal/RaiseJobSignal.routine.pg.sql`: `v_now`; the row, `FOR UPDATE`; the checkpoint, `FOR UPDATE`; a signal is refused on a finished job, over Set or Expired, and at or past the deadline; a child's latch only over Expired; Set; a Suspended job whose checkpoint was Pending goes Ready now. |
| `Tick`, `Crash`, `Lapse`, `FreeLapse` | The environment. |

### ActaWait properties

| Property | Says |
| --- | --- |
| `Fence` | A wait or a sleep call got past the fence only for the execution that held the row. |
| `NoLostWake` | A Suspended job can still be released: its checkpoint is Pending and the row's next run is the checkpoint's deadline, so a raise before the deadline or the claim at it releases the job, or its checkpoint is Expired and the job is due now. |
| `ReadyHasDue` | A Ready job has a next run, so a claim can find it. |
| `SleepWakes` | A sleep still pending while no attempt holds the job leaves it Ready and due no later than the sleep, or already due. The model retries a failed attempt at once; the engine's retry backoff is not modelled. |
| `OneOutcome` | One wait resolves one way for every attempt: never Set for one and timed out for another. |
| `RaiseIsSeen` | Once a raise has set the checkpoint, some attempt's wait is answered Set (temporal). Raises are not told apart. |
| `DeadlineFires` | A deadline that passed resolves the wait (temporal). |
| `SleepEnds` | A sleep that came due is consumed (temporal). |
| `TypeOK` | The variables it names stay in range. |

The temporal properties end at `Stopped`: the job finished, or the model's execution bound was reached.

## ActaStep

One job whose handler runs one named step.
`Mode` says whether it stores a start by request (`recordStart`), always stores one and refuses a second run (`atMostOnce`), or needs no start of its own (`ordinary`).
In each mode the `-db` run sets `Database` and gives the body one write on the step's transaction.
A start commits before the body runs.
The preload is one read with the fence in its `WHERE`.

`CallRetries` is how often the handler itself catches a failed step call and calls the step again in the same attempt.
A start and a record each share-lock the job's row to commit.
The body holds no such lock while it does its work.
Its record takes that lock and the step row, so no reclaim or late step call can change either row between record and commit.
The model keeps the writes private until commit by applying the record then, on the same rows.
A crash before commit drops both writes.
A body that throws drops its write before any failure record.

With no start, the worker remembers the name before sending a record that can commit on its own.
A repeat then asks `start_job_step` and gets the record if it landed.
On the body's transaction the worker remembers the name after commit.
A lost record answer there rolls back, and a lost commit answer ends the attempt.
`rollback` is a commit that threw without landing.
The handler can retry a failed record in the same attempt, but only another attempt can resolve a commit error.

Faults: `crash`, `lose` (a call ran and its answer did not arrive), `lapse` then reclaim (the older attempt lives on beside the newer), `late` (a call the database runs after the handler gave up on it), `throw` (the body throws a failure of its own), which is not counted against `FaultBudget`.

### ActaStep action map

| Action | Code |
| --- | --- |
| `Preload` | `src/Acta/Engine/Worker/Context/RuntimeJobContext.Steps.cs`, `TryGetPreloadedStepAsync`: none on the first execution. `src/Acta/Operations/Execution/GetJobStepState/GetJobStepState.pg.sql`, one read with the fence in its `WHERE` and no lock; `GetJobStepStateHandler.cs` beside it sorts the rows into the steps that replay and the names left to `start_job_step`. A Succeeded step left out of the replay for its size is not modelled: its start answers the record. |
| `SkipStart` | `RuntimeJobContext.Steps.cs`, `RunStepImplAsync`: a start is asked only for an at-most-once step, a step that stores its start, or a remembered name. |
| `StartCall` | `RuntimeJobContext.Steps.cs`; `start_job_step`, `src/Acta/Operations/Execution/StartJobStep/StartJobStep.routine.pg.sql`: the fence, `FOR SHARE`; an absent row is inserted Pending and the body invoked; Succeeded replays; Failed and Interrupted answer as they are; a Pending row under at-most-once becomes Interrupted, and is invoked again otherwise. A Failed row is thrown as `StepFailedException`, which fails the job for good (`src/Acta/Engine/Worker/NonRetryableExceptions.cs`) unless the handler catches it. The model always retries the attempt, which is what a handler that catches it and fails another way gets, and the wider of the two; a handler that catches it and returns is not modelled. |
| `Body` | `RuntimeJobContext.Steps.cs`, `InvokeStepAsync`, and `src/Acta/Handlers/StepContext.cs`: the first ask starts the transaction. A throw rolls it back in `EndAsync`. Under at-most-once, `FailAsync` does that before recording the failure on another connection. Otherwise the attempt fails. |
| `DbRecord` | `RuntimeJobContext.Steps.cs`, `RecordAndCommitAsync`, and `src/Acta/Operations/Execution/RecordJobStep/RecordJobStepHandler.cs`: the success on the body's transaction, with the same fence and version test as `RecordCall`. A stale version leaves both writes to roll back. |
| `Commit` | `RecordAndCommitAsync` calls `CommitStepTransactionAsync`. Success stores both writes. A commit error closes the attempt to further calls (`src/Acta/Handlers/JobContext.Steps.cs`, `CommitUnknown` and `ThrowIfRefused`) and fails it even if the handler returns (`src/Acta/Engine/Worker/HandlerInvocation.cs`). |
| `RecordCall` | `RuntimeJobContext.Steps.cs`, `InvokeStepAsync`: `RememberStored` for a step with no start, then the success when the body asked for no transaction, sent on the hard-stop token; a record the fence let through that wrote nothing is `StepOwnershipLostException`. `RecordFailureAsync` for an at-most-once body that threw. `record_job_step`, `src/Acta/Operations/Execution/RecordJobStep/RecordJobStep.routine.pg.sql`: the fence; with no version, Succeeded is inserted unless a row holds the name; with one, the row is updated at that version. The reset count both paths also test is not modelled. |
| `LateExec` | A start or a record on its own connection, run with no caller waiting. A late record on the body's transaction has no commit and leaves nothing. |
| `Complete`, `Claim`, `Reclaim`, `Lapse`, `Crash` | As in ActaLease, reduced to the status and the execution number. |

### ActaStep properties

| Property | Says |
| --- | --- |
| `Fence` | A step call changed the step's row only for the execution that held the job. |
| `AtMostOnce` | An at-most-once step's body starts at most once across all attempts. |
| `RecordedNeverReruns` | No body starts in an execution claimed after the step was recorded, nor in the attempt that recorded it. |
| `SettledStays` | A step row that is Succeeded or Interrupted does not change. |
| `StartStored` | When a start is requested, a row exists from the moment the body begins, even after rollback. |
| `AtomicWrite` | When the body uses the transaction, exactly one business write commits with Succeeded and none with any other outcome. |
| `SucceededMeansRecorded` | A job that Succeeded recorded its step. It holds for a handler that lets a failed step fail the attempt. |
| `TypeOK` | The variables it names stay in range. |

## Mutations

A mutation is a value of the constant `Mutation` that breaks one thing in a model.
Every property but `TypeOK`, which only bounds the variables, has a mutation that TLC reports.

| Model | Mutation | What it breaks | TLC reports |
| --- | --- | --- | --- |
| ActaLease | `noExecCheck` | The completion's compare-and-swap does not test the execution number. | `Fence` violated |
| ActaLease | `noStatusCheck` | It does not test that the row is Executing, and takes a row with no owner for its own: a row that left Executing has none, so the status test removed alone would change nothing. | `Fence`, `EndOnce`, `ChargeOnce` violated; `SucceededStays`, `CountExact`, `FailedMeansSpent` hold |
| ActaLease | `noOwnerCheck` | It does not test the worker. | Nothing: every invariant holds |
| ActaLease | `reclaimNoRecheck` | The reclaim applies its unlocked batch without judging the row again. | `EndOnce`, `SucceededStays`, `ChargeOnce` violated |
| ActaLease | `runwayFromAnswer` | The worker counts an attempt's deadline from the answer, not from the request's start. | `RunwayMargin`, `NoOverlap`, `RunningOwns` violated |
| ActaLease | `staleCount` | A claim answers a failure count of zero. | `CountExact` violated |
| ActaLease | `finalEarly` | A failure is planned final before the attempts are spent. | `FailedMeansSpent` violated |
| ActaLease | `noRecovery` | No heartbeat takes the recovery pass. | `DeadIsReclaimed`, `UnheldIsReclaimed` violated |
| ActaLease | `noHandBack` | A claim whose token is already cancelled is never handed back. | `ReadyIsClaimed` violated |
| ActaWait | `noCheckpointLock` | The completion as Suspended reads the awaited checkpoint from its snapshot instead of locking it. | `NoLostWake`, `RaiseIsSeen` violated |
| ActaWait | `raiseNoWake` | A raise sets the checkpoint and does not wake the Suspended job. | `NoLostWake`, `RaiseIsSeen` violated |
| ActaWait | `suspendDropsDue` | The completion as Suspended does not copy the deadline into the row's next run. | `NoLostWake`, `DeadlineFires` violated |
| ActaWait | `claimSkipsSuspended` | A claim takes Ready rows only. | `DeadlineFires` violated |
| ActaWait | `noWaitFence` | A wait or sleep call does not test the fence. | `Fence` violated; `NoLostWake` holds |
| ActaWait | `raiseOverExpired` | A raise is accepted over a Set or Expired checkpoint. | `OneOutcome` violated |
| ActaWait | `reclaimKeepsNext` | A reclaim to Ready keeps the row's next run. | `ReadyHasDue` violated; `SleepWakes`, `SleepEnds` hold |
| ActaWait | `sleepDropsDue` | A sleep lands Suspended with no next run. | `SleepWakes`, `SleepEnds` violated |
| ActaStep | `unlockEarly` | Reclaim can take the job between the record and commit. | `Fence` violated |
| ActaStep | `skipStart` | The body runs without the requested start. | `StartStored` violated |
| ActaStep | `recordApart` | The success commits even when the body's transaction rolls back. | `AtomicWrite` violated |
| ActaStep | `commitStale` | A record refused at a stale version still commits the body's write. | `AtomicWrite` violated |
| ActaStep | `retryUnknown` | After a lost commit answer the handler calls the step again in the same attempt. | `RecordedNeverReruns` violated |
| ActaStep | `noInterrupt` | `start_job_step` invokes a Pending at-most-once step again. | `AtMostOnce` violated |
| ActaStep | `noStepFence` | A step call does not test the fence. | `Fence` violated |
| ActaStep | `noVersionCheck` | A record ignores the row's version. | `SettledStays` violated |
| ActaStep | `noPreload` | A later execution does not read the job's steps first. | `RecordedNeverReruns` violated |
| ActaStep | `rememberAfterAnswer` | A step with no start is remembered only once its record has answered that it wrote. | `RecordedNeverReruns` violated |
| ActaStep | `staleIsSuccess` | A success's record that wrote nothing is taken as written. | `SucceededMeansRecorded` violated |

Mutations that break nothing, and why:

- `noOwnerCheck`: an execution number names one claim by one worker, and only a claim changes it, so the owner test in the compare-and-swap refuses nothing the number does not already refuse.
  It is a second lock on the same door, not a defect.
- `noStatusCheck` against `SucceededStays`, `CountExact` and `FailedMeansSpent`: a failed completion writes an absolute failure count (the claimed count plus one) and a repeat carries the same plan, so a completion that lands on a row a reclaim already returned does not miscount.
  `reclaimNoRecheck`, `staleCount` and `finalEarly` are the mutations for those three.
- `noWaitFence` against `NoLostWake`, checked on waits with no bound: a stale attempt's wait call arms the checkpoint exactly as the current attempt's would.
- `reclaimKeepsNext` against `SleepWakes` and `SleepEnds`: a claim leaves the past next run in place, so the row a reclaim returns is still due.
  `sleepDropsDue` is the mutation for those two.

## Runs that must report a violation

Beside the mutations, these configurations with no mutation report `NoOverlap` violated, each a documented limit.

| Run | Why |
| --- | --- |
| `ActaLease.pause-overlap` | A process frozen past its lease while its handler is in flight: the lease lapses, recovery reclaims the job, another worker starts it, and the frozen process still has handler code to run when it wakes. Its Acta writes are refused by the fence. `docs/known-limitations.md`. |
| `ActaLease.stop-overlap` | The same with the process's clock stood still, so its own deadline has not passed when it wakes; a beat that runs after it wakes cancels the attempt. |
| `ActaLease.ignorecancel-overlap` | Renewals stop for a lease (an outage, or beats that do not come), the worker cancels the attempt at its deadline, the handler ignores the token, recovery reclaims, and a second attempt starts beside it. `docs/known-limitations.md`. |

With no process frozen and no handler ignoring its token, `NoOverlap`, `RunwayMargin` and `RunningOwns` hold in every run without a mutation that checks them: under crash, outage, lost answers and skipped renewals together, under late requests with crash and lost answers, and with beats that come at any time.
No run has all of those faults at once.
That rests on the assumptions stated under ActaLease: a handler that honours its token ends within `TTL - RUNWAY` of the cancel, and a running process fires a deadline when it comes due.
What the database promises (`Fence`, `EndOnce`, `SucceededStays`, `ChargeOnce`, `CountExact`, `FailedMeansSpent`) holds under the three overlap faults too, each with crash and lost answers: the `-core` runs.

## Dialects

Only PostgreSQL's files were modelled.
Where another provider orders things differently:

- SQL Server takes an application lock named for the checkpoint before the rows, in `raise_job_signal` and in `complete_executions`, and reads the awaited checkpoint under `UPDLOCK`.
  The effect the model relies on, that the completion sees a raise that committed first, is stated there too; it was not checked separately.
- SQLite runs every mutation of the database inside one writer's transaction, so every action here is serial there.
  A start on SQLite also lapses the leases of this machine's workers whose process has ended (`src/Acta/Engine/Worker/WorkerRuntimeInitializer.cs`); that path is not modelled.
- CockroachDB and YugabyteDB are not modelled; `docs/sql-internals.md`, "A read after a lock", lists what differs.

## Not modelled

- Operator verbs: restart, cancel, pause, resume, reschedule, retire; a reset of the job's state.
- Which control-flow exception an attempt obeys.
- More than one job: batches in one claim, completion or reclaim, the lock order across rows, the claim lock, the claim watermark and the claim's pacing.
- Lanes, slots, schedules and firings, permanent jobs, rate meters, handler locks and holds, concurrency keys, the outbox.
- Worker rows: registration, the dead-worker mark, drain and host stop.
- Children beyond one latch: a child's landing inside `complete_executions`, waits on several children, the stale-latch backstop.
- Several waits in one handler, a cleared or consumed signal, variables and typed maps.
- A sequence number's take and a sequence's floor: each writes a row that no claim, lease, wait or step statement reads, the take on a step's or a caller's transaction.
- The work before the first database ask, the calls refused after it, and how the body acquires and uses its connection.
  The step model counts one business write and leaves out its locks, the order of calls on the transaction and any effects made apart.
- Steps that end the job by a control call or report an unknown outside effect, a handler retrying a body that threw, step results and their size limits, nested steps and steps under different names in parallel.
- Clock error other than a stopped worker clock: drift in rate, a database clock that steps, skew between database nodes.
- Anything past the bounds of the configurations: their numbers of executions, workers and fault events, one job, one step, one checkpoint.
  In ActaWait the clock stops at `MaxNow`, so a deadline armed too late to come due by then never fires there, and a liveness run says nothing about it.
