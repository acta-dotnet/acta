-- Acta ledger checks.
--
-- Every query answers one question about a trial. Unless marked otherwise each MUST return zero rows.
-- They read only the durable ledger Acta wrote about itself while under attack: no harness tables,
-- no instrumentation. That is deliberate - a seal whose evidence the harness invented certifies the
-- harness, not the system.
--
-- Acta Verify runs this file against every trial's schema once the trial is over. Its marker decides
-- when a check applies: [any time] checks always run, [QUIESCED ONLY] checks run only when the trial
-- resolved its accepted work, the [INVERTED] check is fault-landed evidence for the cases that kill a
-- busy worker, and [MEASURED] checks report their row and never fail. A check whose shape a trial did
-- not seed returns zero rows.
--
-- `{s}` is the schema prefix: the trial's schema on PostgreSQL and SQL Server, `main.acta_` on SQLite.
-- `{reclaim_due}` is the instant, in the dialect's instant encoding, one reclaim window after `r.lease_expires_at_utc`:
-- the trial's longest lease plus heartbeat. `{reclaim_batch}` is the most orphaned events one instant may hold (check 19).
-- The runner substitutes all three.
--
-- Every code literal names its member, `4 /* EntityKind.Job */`, and CertificationTests checks each value
-- against Acta's enums. The attempt endings are the four job.execution-* events and job.failed: one per ended attempt.
--
-- TIMING - the evidence MUST stamp LeaseTtl, HeartbeatInterval and WorkerDeadAfter, because
-- every property here is timing-dependent. A shorter lease manufactures more handler overlap than
-- production would ever see by reclaiming live-but-slow workers sooner; a longer one hides overlap
-- production does see. The chaos scenario leaves the three at the framework defaults in the check
-- and release suites, a 45 s heartbeat, a 180 s lease, and dead after 315 s, so those runs certify
-- the shipped configuration. The two windows differ, which is why reclaim leads dead-marking.
--
-- SCOPE - stated so no reader over-reads a green result. Most checks derive from the ledger alone.
-- Checks 7, 10, 13, 14 and 15 additionally need the witness notes the chaos shapes' bodies write via
-- ctx.NoteAsync, because `steps` keeps no per-attempt history and the claim writes no event.
--
-- Still absent, and not claimed anywhere below: handler-body overlap, which needs enter/exit notes
-- plus an external kill record carrying the killer's own timestamp. Nothing here says "lease
-- exclusivity"; see check 1 for what is actually proven instead.

-- ---------------------------------------------------------------------------------------------
-- 1. execution-event ownership consistency               [any time]
-- ---------------------------------------------------------------------------------------------
-- No two workers ever finished the same attempt. `jobs_state.execution_number` is incremented
-- atomically on each claim, and every attempt ending carries it beside `worker_id`, which
-- recovery fills with the worker that held the lapsed lease, so a finish recorded under a second worker
-- surfaces exactly, with no clock reasoning at all. A finish with no worker stores `worker_id` 0 and
-- names no second worker.
--
-- This is NOT lease exclusivity. The claim writes no event, so it cannot see a second claim of an
-- attempt that never finished, and it cannot detect two overlapping claims that carried different
-- execution numbers. Report it by this name.
SELECT 'exec-event-ownership' AS check_name, entity_id AS job_id, execution_number, COUNT(DISTINCT worker_id) AS workers
FROM   {s}events
WHERE  entity_code = 4 /* EntityKind.Job */
  AND  event_code IN (
           9 /* EventCode.JobExecutionFailed */, 10 /* EventCode.JobExecutionOrphaned */, 11 /* EventCode.JobExecutionSucceeded */,
           12 /* EventCode.JobExecutionYielded */, 13 /* EventCode.JobFailed */) AND execution_number IS NOT NULL AND worker_id <> 0
GROUP  BY entity_id, execution_number
HAVING COUNT(DISTINCT worker_id) > 1;

-- ---------------------------------------------------------------------------------------------
-- 2. no attempt finishes twice                           [any time]
-- ---------------------------------------------------------------------------------------------
-- No attempt records two outcomes.
--
-- An attempt with no finish is legal and deliberately not asserted against. Two live workers can
-- claim the same recurring slot moments apart and take different execution numbers: the later one
-- completes, the earlier one's completion is refused on a stale version, and a refused completion
-- writes no event, so its attempt has no finish forever. Nothing was lost or repeated - the job ran
-- once - and the refusal is deliberate engine behaviour with a spec of its own. Unclosed attempts are
-- covered where they actually matter by check 4, which asks whether any job was left mid-flight.
SELECT 'attempt-pairing' AS check_name, entity_id AS job_id, execution_number, COUNT(*) AS finished
FROM   {s}events
WHERE  entity_code = 4 /* EntityKind.Job */
  AND  event_code IN (
           9 /* EventCode.JobExecutionFailed */, 10 /* EventCode.JobExecutionOrphaned */, 11 /* EventCode.JobExecutionSucceeded */,
           12 /* EventCode.JobExecutionYielded */, 13 /* EventCode.JobFailed */) AND execution_number IS NOT NULL
GROUP  BY entity_id, execution_number
HAVING COUNT(*) > 1;

-- ---------------------------------------------------------------------------------------------
-- 3. namespace isolation                                 [any time]
-- ---------------------------------------------------------------------------------------------
-- No attempt ever ran on a worker of another namespace than the job's, and none was recorded under
-- another namespace. A worker claiming work it does not own is the worst failure this model can have,
-- and it is silent without an explicit check. Each ended attempt's event names the attempt's worker, and
-- the event's own namespace is the job's, written from the job, so only the worker can show the breach.
SELECT 'namespace-isolation' AS check_name, e.entity_id AS job_id, j.namespace_id AS job_ns,
       e.namespace_id AS event_ns, e.worker_id, w.namespace_id AS worker_ns
FROM   {s}events e
JOIN   {s}jobs j ON j.job_id = e.entity_id
LEFT JOIN {s}workers w ON w.worker_id = e.worker_id
WHERE  e.entity_code = 4 /* EntityKind.Job */
  AND  e.event_code IN (
           9 /* EventCode.JobExecutionFailed */, 10 /* EventCode.JobExecutionOrphaned */, 11 /* EventCode.JobExecutionSucceeded */,
           12 /* EventCode.JobExecutionYielded */, 13 /* EventCode.JobFailed */)
  AND  (e.namespace_id <> j.namespace_id OR w.namespace_id <> j.namespace_id);

-- ---------------------------------------------------------------------------------------------
-- 4. no stranded work                                    [QUIESCED ONLY]
-- ---------------------------------------------------------------------------------------------
-- Nothing is left mid-flight once the trial is over: no job still Executing.
--
-- Note what this does NOT assert: that every job Succeeded. A realistic workload contains shapes
-- designed to fail, so "everything is Succeeded" would fail a healthy trial. Terminal-state
-- completeness is the invariant that must hold here; each job's expected outcome belongs to the
-- harness's outcome check, which reconciles every logical job against its model.
--
-- One exception: a system job no live worker had the chance to reclaim. A trial's workers stop with
-- the trial, and sys.alerts fires on every minute, so a check that follows a fire meets an attempt
-- the stop left behind, whose lease then lapses before the check reads it. A worker reclaims a
-- lapsed lease within a window of it (a recovery pass falls due one lease after the last, and a
-- heartbeat takes it), so the attempt is exempt unless a worker of its namespace beat after that
-- window: a beat that late says a pass ran, and a pass reclaims every lapsed lease. A user job
-- left Executing always fails.
SELECT 'no-stranded-work' AS check_name, r.job_id, r.job_status_code, r.leased_by_worker_id
FROM   {s}jobs_state r
JOIN   {s}jobs j ON j.job_id = r.job_id
JOIN   {s}definitions d ON d.definition_id = j.definition_id
WHERE  r.job_status_code = 50 /* JobStatus.Executing */
  AND  NOT (d.definition_name LIKE 'sys.%'
            AND NOT EXISTS (SELECT 1 FROM {s}workers w
                            WHERE w.namespace_id = j.namespace_id AND w.last_seen_at_utc > {reclaim_due}));

-- ---------------------------------------------------------------------------------------------
-- 5. expected outcome per job shape                      [retired]
-- ---------------------------------------------------------------------------------------------
-- The harness's outcome check owns each job's expected terminal state and result, so this file keeps
-- no second copy of it. The at-most-once charge may end Failed there, and only there: a kill inside
-- its body terminalizes the ambiguity instead of running the charge again, and its real assertion is
-- check 10, which counts how many times the body ran.

-- ---------------------------------------------------------------------------------------------
-- 6. terminal-state integrity                            [QUIESCED ONLY]
-- ---------------------------------------------------------------------------------------------
-- A job that reached a terminal status holds no execution lease.
SELECT 'terminal-integrity' AS check_name, r.job_id, r.job_status_code, r.leased_by_worker_id
FROM   {s}jobs_state r
WHERE  r.job_status_code IN (100 /* JobStatus.Succeeded */, 200 /* JobStatus.Failed */, 220 /* JobStatus.Cancelled */)
  AND  r.leased_by_worker_id IS NOT NULL;

-- ---------------------------------------------------------------------------------------------
-- 7. no step body ran twice in an attempt or after its success   [QUIESCED ONLY]
-- ---------------------------------------------------------------------------------------------
-- The witness for the differentiating claim, and the reason the note API exists: "kill the worker,
-- completed steps do not re-run."
--
-- `steps` keeps only current state - one row per (job, name), UPDATE-in-place, no per-attempt
-- history - so a body that ran twice leaves no trace there. The witness is the note each body writes
-- before doing its work, which records the execution that wrote it, and the note the handler writes
-- once the step returns. Three rules read them, and a row from any is a violation.
--
-- No attempt writes two `step-body` notes for one succeeded step. One attempt runs the handler once
-- from the top, so it runs a step's body at most once. A second note from a later attempt is legal on
-- its own: at-least-once means a body interrupted before its outcome committed runs again.
--
-- No body writes a `step-body-after-success` note. Each body reads its own step row before its note
-- and writes this one when the row already holds a recorded success. Only a body the engine ran after
-- its step completed, in any attempt, can find one; ChaosJobs says why a legitimate re-run always
-- reads Pending.
--
-- No body runs in a later attempt than a `step-done` note for its step. The handler writes that note
-- once RunStepAsync returns, which it does only for a success already committed, so a body note from a
-- later execution is a body the engine ran after its success, even one a regression erased before the
-- body read its row. The workloads never restart or reset a job, the one legitimate way to run it again.
-- A kill between the success's commit and the note leaves no witness of that success, so a regression
-- that erases exactly that one goes unseen here; the engine's own step specs cover the guard itself.
--
-- Counting and the body's own read, not timestamps. Comparing a note's time against the step's
-- `modified_at_utc` reads "note after success" as a replay, and that is wrong under load: every
-- routine captures its clock at entry, so a write blocked on locks lands with a stale stamp, and a
-- step's `modified_at_utc` can even precede its own `created_at_utc`.
SELECT 'step-replay' AS check_name, s.job_id, n.execution_number, n.event_message AS note, n.notes
FROM   {s}steps s
JOIN   (SELECT entity_id, event_message, execution_number, COUNT(*) AS notes
        FROM   {s}events
        WHERE  entity_code = 4 /* EntityKind.Job */ AND event_code = 15 /* EventCode.JobNoteRecorded */
        GROUP BY entity_id, event_message, execution_number) n
  ON   n.entity_id = s.job_id
 AND   n.event_message{bytewise} = CONCAT('step-body ', s.step_name)   -- CONCAT: || is not SQL Server
WHERE  s.step_status_code = 100 /* StepStatus.Succeeded */
  AND  n.notes > 1
UNION  ALL
SELECT 'step-replay', entity_id, execution_number, event_message, COUNT(*)
FROM   {s}events
WHERE  entity_code = 4 /* EntityKind.Job */ AND event_code = 15 /* EventCode.JobNoteRecorded */ AND event_message LIKE 'step-body-after-success %'
GROUP  BY entity_id, execution_number, event_message
UNION  ALL
SELECT 'step-replay', b.entity_id, b.execution_number, b.event_message, COUNT(*)
FROM   {s}events b
JOIN   {s}events d
  ON   d.entity_id = b.entity_id
 AND   d.entity_code = 4 /* EntityKind.Job */ AND d.event_code = 15 /* EventCode.JobNoteRecorded */
 AND   d.event_message = REPLACE(b.event_message, 'step-body ', 'step-done ')
 AND   d.execution_number < b.execution_number
WHERE  b.entity_code = 4 /* EntityKind.Job */ AND b.event_code = 15 /* EventCode.JobNoteRecorded */ AND b.event_message LIKE 'step-body %'
GROUP  BY b.entity_id, b.execution_number, b.event_message;

-- ---------------------------------------------------------------------------------------------
-- 8. the chaos was real                                  [INVERTED: must return exactly one row]
-- ---------------------------------------------------------------------------------------------
-- A run in which nothing was reclaimed proves nothing, and would pass every check above trivially.
-- This is the guard against a green seal that means nothing, applied to the cases that kill a busy
-- worker: a missing row leaves the trial INCONCLUSIVE, never PASS.
--
-- Recovery can write JobExecutionOrphaned (10) on lease expiry while WorkerDied (47) stays at zero.
-- The worker count is diagnostic. A reclaim that spends the job's last attempt writes JobFailed (13),
-- so the orphan count is a lower bound. Recurring system slots can also lose a lease. Count those
-- separately so that the ordinary jobs checked by AttemptEvidence have to explain the entire remainder.
--
-- JobsOptions.Advanced.LeaseTtl defaults to 180 seconds and the recovery pass runs once a lease, so a
-- killed worker's job is not reclaimable for up to two leases. A workload that drains faster than that
-- reports zero reclaims no matter how many workers were killed. Size a chaos run by duration against
-- that floor, never by job count.
SELECT 'chaos-was-real' AS check_name,
       SUM(CASE WHEN e.event_code = 10 /* EventCode.JobExecutionOrphaned */ THEN 1 ELSE 0 END) AS orphaned_attempts,
       SUM(CASE WHEN e.event_code = 10 /* EventCode.JobExecutionOrphaned */ AND d.definition_name LIKE 'sys.%'
                THEN 1 ELSE 0 END) AS system_orphans,
       SUM(CASE WHEN e.event_code = 47 /* EventCode.WorkerDied */ THEN 1 ELSE 0 END) AS workers_marked_dead
FROM   {s}events e
LEFT   JOIN {s}jobs j ON e.entity_code = 4 /* EntityKind.Job */ AND j.job_id = e.entity_id
LEFT   JOIN {s}definitions d ON d.definition_id = j.definition_id
WHERE  e.event_code IN (10 /* EventCode.JobExecutionOrphaned */, 47 /* EventCode.WorkerDied */)
HAVING SUM(CASE WHEN e.event_code = 10 /* EventCode.JobExecutionOrphaned */ THEN 1 ELSE 0 END) > 0;

-- ---------------------------------------------------------------------------------------------
-- 9. how far the recorded clock ran backwards across a job's attempts  [MEASURED: always reports, never fails]
-- ---------------------------------------------------------------------------------------------
-- Within one job, attempts run in strictly increasing `execution_number` order: attempt k ends before
-- attempt k + 1 can be claimed, so a later attempt carrying an earlier `created_at_utc` than an
-- earlier attempt of the same job means the recorded clock moved backwards between them. Reported,
-- never asserted, because a write blocked on locks lands with the stamp its routine captured at entry.
--
-- `events.event_id` is sequence-cached and carries no global write order across sessions, so this
-- check observes only cross-attempt transitions within one job and reports how many such transitions
-- existed (`attempt_transitions`); backsteps between unrelated single-attempt jobs or within one
-- attempt are not observable here.
SELECT 'clock-backsteps' AS check_name,
       COALESCE(SUM(CASE WHEN ordered.created_at_utc < ordered.previous_created_at_utc THEN 1 ELSE 0 END), 0) AS backwards_writes,
       COALESCE(SUM(CASE WHEN ordered.previous_execution_number IS NOT NULL AND ordered.execution_number > ordered.previous_execution_number THEN 1 ELSE 0 END), 0) AS attempt_transitions
FROM   (SELECT execution_number,
               created_at_utc,
               LAG(execution_number) OVER (PARTITION BY entity_id ORDER BY execution_number, created_at_utc) AS previous_execution_number,
               LAG(created_at_utc) OVER (PARTITION BY entity_id ORDER BY execution_number, created_at_utc) AS previous_created_at_utc
        FROM   {s}events
        WHERE  entity_code = 4 /* EntityKind.Job */
          AND  execution_number IS NOT NULL) ordered
HAVING COUNT(*) >= 0;

-- ---------------------------------------------------------------------------------------------
-- 10. an AtMostOnce body never ran twice                 [any time]
-- ---------------------------------------------------------------------------------------------
-- The double-spend claim. `AtMostOnce` promises a body runs zero or one times: on replay the step is
-- poisoned rather than re-entered, and the caller gets StepInterruptedException instead of a second
-- charge. `steps` cannot show this - one row per (job, name), updated in place - so the witness is
-- the note the body writes before doing its work, which commits in its own operation and therefore
-- survives when the step's own outcome does not.
--
-- Zero notes is legal and common: the kill landed before the engine admitted the body. The violation
-- is strictly more than one, which is a body that ran again under a contract that forbids it.
SELECT 'at-most-once' AS check_name, n.job_id, n.bodies
FROM   (SELECT entity_id AS job_id, COUNT(*) AS bodies
        FROM   {s}events
        WHERE  entity_code = 4 /* EntityKind.Job */ AND event_code = 15 /* EventCode.JobNoteRecorded */ AND event_message = 'charge-body'
        GROUP  BY entity_id) n
WHERE  n.bodies > 1;

-- ---------------------------------------------------------------------------------------------
-- 11. every relayed outbox job landed Succeeded          [QUIESCED ONLY]
-- ---------------------------------------------------------------------------------------------
-- The ledger-reachable half of the outbox certification. The staging table lives in the producer's
-- database, which this file - bound to the Acta schema - cannot reach, so the check is split across
-- that ownership seam: the chaos case probes the producer for *drained* (zero rows Pending or Claimed after
-- quiesce) and bridges staged operation counts to the ledger for *delivered* (every committed
-- operation's job exists; a deduplicated handoff counts as delivered). What the ledger alone can
-- assert is what happened AFTER the handoff: every job the relay created ran to Succeeded. The staged
-- rows target a handler with no designed failure, so any other terminal state is a real finding.
-- Relayed jobs are recognized by the idempotency key the producer mints (`outbox-{n}`); a trial
-- that staged nothing passes this check vacuously, and the chaos case reads it inconclusive.
SELECT 'outbox-relayed-outcome' AS check_name, r.job_id, r.job_status_code
FROM   {s}jobs_state r
JOIN   {s}jobs j ON j.job_id = r.job_id
WHERE  j.idempotency_key LIKE 'outbox-%'
  AND  r.job_status_code <> 100 /* JobStatus.Succeeded */;

-- ---------------------------------------------------------------------------------------------
-- 12. how many outbox rows the relay delivered           [MEASURED: always reports, never fails]
-- ---------------------------------------------------------------------------------------------
-- The number the chaos case pairs with its producer-side staged count: only the harness can see both
-- databases, so the ledger half is reported here and the case's outbox-delivered check asserts the pair.
SELECT 'outbox-relayed' AS check_name, COUNT(*) AS relayed_jobs
FROM   {s}jobs j
WHERE  j.idempotency_key LIKE 'outbox-%'
HAVING COUNT(*) >= 0;

-- ---------------------------------------------------------------------------------------------
-- 13. tenant context survived every hop                  [any time]
-- ---------------------------------------------------------------------------------------------
-- The tenant supplied at enqueue is the tenant the handler observed. Deliberately NOT a comparison of
-- events.tenant_id to jobs.tenant_id: those are two projections of one stored value, so that query
-- passes by construction and proves nothing. The handler notes the TenantName it actually saw, which
-- is the far side of enqueue, claim, dispatch and payload decode, and this compares that against the
-- row the job was stored with.
--
-- Not a security claim. docs/developer-guide.md states plainly that the tenant field is not a security
-- or isolation boundary; this asserts that the value survives intact, not that it confines anything.
SELECT 'tenant-context' AS check_name, e.entity_id AS job_id, e.event_message AS observed, COALESCE(t.tenant_name, '-') AS job_tenant
FROM   {s}events e
JOIN   {s}jobs j ON j.job_id = e.entity_id
LEFT   JOIN {s}tenants t ON t.tenant_id = j.tenant_id
WHERE  e.entity_code = 4 /* EntityKind.Job */ AND e.event_code = 15 /* EventCode.JobNoteRecorded */
  AND  e.event_message LIKE 'tenant %'
  AND  e.event_message{bytewise} <> CONCAT('tenant ', COALESCE(t.tenant_name, '-'));

-- ---------------------------------------------------------------------------------------------
-- 14. the rate meter never over-admitted                 [COMPUTED IN PROCESS: see LedgerValidation]
-- ---------------------------------------------------------------------------------------------
-- The rate-limit claim: a definition declaring a rate never starts more handlers inside a window than
-- its meter allows, while workers are being killed and their attempts reclaimed and re-run. Chaos runs
-- three meters side by side, `metered-10`, `metered-50`, and `metered-100` at 10/s, 50/s, and 100/s,
-- and each is checked against its own budgets, so one meter admitting on another's turns fails too.
--
-- The witness is the `metered-admitted` note each metered body writes as its first action (event
-- code 15), one per admitted attempt. Admission is metered per attempt, after the claim and
-- before the body, so a reclaimed attempt that runs again is metered again; `steps` keeps one row
-- per (job, name) and updates it in place, so it cannot count starts at all.
--
-- The contract is an upper envelope, not a smooth rate. For a declared rate of R starts per second
-- with burst B, the meter starts at most R*T + B in any window of T seconds. A note is stamped a
-- little after its start, so the notes are counted against R*(T + L) + B, L being the longest that
-- lag is taken to be: one second. The burst is one second's worth of the rate, so the budgets for one
-- and ten seconds are 30 and 120 at 10/s, 150 and 600 at 50/s, and 300 and 1,200 at 100/s.
--
-- This is the one check that is not SQL. Counting a sliding window needs timestamp arithmetic, and
-- date addition has three different spellings across the providers this file runs on unchanged.
-- LedgerValidation reads each rate-limited definition's note instants over the same connection,
-- counts the windows in process, and records `rate-contract` beside these checks: one failure per
-- window over budget, plus the admitted total and the busiest window of each length, so a passing
-- trial shows its numbers too.
--
-- Read those numbers with check 9 beside them. A note blocked on locks lands with the stamp its
-- routine captured at entry, so a run whose recorded clock stepped backwards can bunch admissions
-- into a window they did not belong to. Check 9 sees host clock backsteps on multi-attempt jobs,
-- though not lock-delayed stamp inversions between unrelated single-attempt admissions.

-- ---------------------------------------------------------------------------------------------
-- 15. lane members kept strict positions and did not start before the previous finish stamp [QUIESCED ONLY]
-- ---------------------------------------------------------------------------------------------
-- What this proves without ordered event ids: within each lane, consecutive members carry strictly
-- increasing `lane_position`, no later member noted a start or ended an attempt while the earlier
-- member recorded no finish at all, and neither the later member's first note nor its first
-- attempt-ending carries a `created_at_utc` earlier than the earlier member's last attempt-ending
-- `created_at_utc`, through kills, reclaims, and re-runs.
--
-- What this cannot prove on its own: an event id carries no global write order across sessions, so
-- two events of different jobs that share a stamp are not ordered (a tie passes), a finish that took
-- its stamp before waiting on a lock can hide an overtake inside that wait, a recorded clock that ran
-- backwards can flag a valid pair, and a later member claimed early but silent until the earlier one
-- finished escapes this check. Consecutive pairs are enough because each member finishes after it
-- starts, so the order is transitive.
SELECT 'lane-order' AS check_name, p.lane_id, p.job_id AS earlier_job, p.next_job_id AS later_job
FROM   (SELECT r.lane_id, r.job_id, r.lane_position,
               LEAD(r.job_id) OVER (PARTITION BY r.lane_id ORDER BY r.lane_position, r.job_id) AS next_job_id,
               LEAD(r.lane_position) OVER (PARTITION BY r.lane_id ORDER BY r.lane_position, r.job_id) AS next_lane_position
        FROM   {s}jobs_state r
        WHERE  r.lane_id IS NOT NULL) p
LEFT   JOIN (SELECT entity_id, MIN(created_at_utc) AS first_start
             FROM   {s}events
             WHERE  entity_code = 4 /* EntityKind.Job */
               AND  event_code IN (
                        9 /* EventCode.JobExecutionFailed */, 10 /* EventCode.JobExecutionOrphaned */, 11 /* EventCode.JobExecutionSucceeded */,
                        12 /* EventCode.JobExecutionYielded */, 13 /* EventCode.JobFailed */, 15 /* EventCode.JobNoteRecorded */)
             GROUP  BY entity_id) s ON s.entity_id = p.next_job_id
LEFT   JOIN (SELECT entity_id, MAX(created_at_utc) AS last_finish
             FROM   {s}events
             WHERE  entity_code = 4 /* EntityKind.Job */
               AND  event_code IN (
                        9 /* EventCode.JobExecutionFailed */, 10 /* EventCode.JobExecutionOrphaned */, 11 /* EventCode.JobExecutionSucceeded */,
                        12 /* EventCode.JobExecutionYielded */, 13 /* EventCode.JobFailed */)
             GROUP  BY entity_id) f ON f.entity_id = p.job_id
WHERE  p.next_job_id IS NOT NULL
  AND  (p.next_lane_position <= p.lane_position
        OR (s.first_start IS NOT NULL AND (f.last_finish IS NULL OR s.first_start < f.last_finish)));

-- ---------------------------------------------------------------------------------------------
-- 16. every lane drained                                  [QUIESCED ONLY]
-- ---------------------------------------------------------------------------------------------
-- No laned job is left behind once the trial is over: none Ready, Blocked, Suspended, or Paused.
-- Check 4 covers only rows in flight, and a lane whose promotion was lost strands its members
-- Blocked, which nothing in flight would show.
SELECT 'lane-drained' AS check_name, r.job_id, r.lane_id, r.job_status_code
FROM   {s}jobs_state r
WHERE  r.lane_id IS NOT NULL
  AND  r.job_status_code NOT IN (100 /* JobStatus.Succeeded */, 200 /* JobStatus.Failed */, 220 /* JobStatus.Cancelled */);

-- ---------------------------------------------------------------------------------------------
-- 17. where the chaos landed                             [MEASURED: always reports, never fails]
-- ---------------------------------------------------------------------------------------------
-- Check 8 proves kills reclaimed something; this says which of the shapes that exist to be
-- interrupted they reached: the at-most-once charge (check 10), the three meters (check 14), and the
-- laned jobs (checks 15-16). A zero means that shape's checks ran with no kill in flight and prove
-- less than their names say.
SELECT 'chaos-by-shape' AS check_name,
       SUM(CASE WHEN d.definition_name = 'at-most-once-charge' THEN 1 ELSE 0 END) AS charges_orphaned,
       SUM(CASE WHEN d.definition_name LIKE 'metered-%' THEN 1 ELSE 0 END) AS metered_orphaned,
       SUM(CASE WHEN d.definition_name = 'laned' THEN 1 ELSE 0 END) AS laned_orphaned
FROM   {s}events e
JOIN   {s}definitions d ON d.definition_id = e.definition_id
WHERE  e.event_code = 10 /* EventCode.JobExecutionOrphaned */
HAVING COUNT(*) >= 0;

-- ---------------------------------------------------------------------------------------------
-- 18. every alertable event names its attempt            [any time]
-- ---------------------------------------------------------------------------------------------
-- An alert's mark is the execution number of the event that last moved it, so every event the
-- alert projector reads carries one; check 2 holds the other half, at most one ending per attempt.
SELECT 'alertable-execution' AS check_name, e.entity_id AS job_id, e.event_id, e.event_code
FROM   {s}events e
WHERE  e.entity_code = 4 /* EntityKind.Job */
  AND  e.event_code IN (
           9 /* EventCode.JobExecutionFailed */, 10 /* EventCode.JobExecutionOrphaned */, 11 /* EventCode.JobExecutionSucceeded */,
           13 /* EventCode.JobFailed */)
  AND  e.execution_number IS NULL;

-- ---------------------------------------------------------------------------------------------
-- 19. no reclaim took more than its batch                [any time]
-- ---------------------------------------------------------------------------------------------
-- One reclaim call settles at most a batch of stuck jobs in one transaction, and a recovery pass calls until a call
-- settles none. On PostgreSQL, CockroachDB and YugabyteDB a call reads the clock once, to the microsecond, and stamps
-- every orphaned event it writes with that. More orphaned events of one namespace at one instant than a batch is
-- therefore one call that took too many, the unbounded transaction that outran its command timeout and rolled back
-- on YugabyteDB.
--
-- `{reclaim_batch}` is the batch size. The check does not run on SQLite or SQL Server: their instant is a millisecond,
-- which any number of calls can share, so a count at one instant says nothing of one call. The mass-orphan case holds
-- the bound on every database from what each call answered (ReclaimCalls.Check).
SELECT 'reclaim-batch' AS check_name, namespace_id, created_at_utc, COUNT(*) AS orphaned
FROM   {s}events
WHERE  entity_code = 4 /* EntityKind.Job */ AND event_code = 10 /* EventCode.JobExecutionOrphaned */
GROUP  BY namespace_id, created_at_utc
HAVING COUNT(*) > {reclaim_batch};

-- ---------------------------------------------------------------------------------------------
-- 20. no wait ended before its due instant               [any time]
-- ---------------------------------------------------------------------------------------------
-- A sleep's timer is Consumed, and a signal's or a child's wait Expired, only at or after the instant it was due. A job
-- that wakes early still ends with the result its model expects, so nothing else in this file or in the outcome check
-- would show it. Both instants are the database's: one was stored when the wait began, the other when it ended.
SELECT 'wait-not-early' AS check_name, c.job_id, c.checkpoint_kind_code, c.checkpoint_name, c.due_at_utc, c.modified_at_utc
FROM   {s}checkpoints c
WHERE  c.modified_at_utc < c.due_at_utc
  AND  (c.checkpoint_kind_code = 30 /* CheckpointKind.Timer */ AND c.checkpoint_status_code = 120 /* CheckpointStatus.Consumed */
        OR c.checkpoint_kind_code IN (20 /* CheckpointKind.Signal */, 50 /* CheckpointKind.Child */)
           AND c.checkpoint_status_code = 150 /* CheckpointStatus.Expired */);

-- ---------------------------------------------------------------------------------------------
-- 21. every finished job left its ending                 [QUIESCED ONLY]
-- ---------------------------------------------------------------------------------------------
-- A job that records its history at Audit and landed Succeeded or Failed holds the event of the attempt that ended it.
-- Check 2 holds the other half, at most one ending per attempt: a ledger with no events at all passes every check that
-- reads them.
SELECT 'finish-recorded' AS check_name, r.job_id, r.execution_number, r.job_status_code
FROM   {s}jobs_state r
JOIN   {s}jobs j ON j.job_id = r.job_id
LEFT   JOIN {s}events e ON e.entity_code = 4 /* EntityKind.Job */ AND e.entity_id = r.job_id AND e.execution_number = r.execution_number
       AND  (r.job_status_code = 100 /* JobStatus.Succeeded */ AND e.event_code = 11 /* EventCode.JobExecutionSucceeded */
             OR r.job_status_code = 200 /* JobStatus.Failed */ AND e.event_code IN (
                    9 /* EventCode.JobExecutionFailed */, 10 /* EventCode.JobExecutionOrphaned */, 13 /* EventCode.JobFailed */))
WHERE  r.job_status_code IN (100 /* JobStatus.Succeeded */, 200 /* JobStatus.Failed */)
  AND  j.event_recording_code = 20 /* EventRecording.Audit */
  AND  e.entity_id IS NULL;

-- ---------------------------------------------------------------------------------------------
-- 22. a job and its state row come as a pair and name one namespace   [any time]
-- ---------------------------------------------------------------------------------------------
-- The routines write the two in one transaction and retention deletes them in one. A job without a state row is never
-- claimed, and a state row without a job has nothing to run. `jobs_state.namespace_id` is a copy of the job's, and the
-- claim reads the copy alone, so a state row under another namespace would be claimed there. Check 3 names the attempts
-- such a row ran; this names the row itself, before any attempt.
SELECT 'job-state' AS check_name, j.job_id, j.namespace_id AS job_ns, r.namespace_id AS state_ns
FROM   {s}jobs j
LEFT   JOIN {s}jobs_state r ON r.job_id = j.job_id
WHERE  r.job_id IS NULL OR r.namespace_id <> j.namespace_id
UNION  ALL
SELECT 'job-state', r.job_id, NULL, r.namespace_id
FROM   {s}jobs_state r
WHERE  NOT EXISTS (SELECT 1 FROM {s}jobs j WHERE j.job_id = r.job_id);

-- ---------------------------------------------------------------------------------------------
-- 23. a schedule and its state row come as a pair and name one namespace   [any time]
-- ---------------------------------------------------------------------------------------------
-- Check 22 for a schedule: `schedules_state.namespace_id` is a copy of the schedule's.
SELECT 'schedule-state' AS check_name, s.schedule_id, s.namespace_id AS schedule_ns, st.namespace_id AS state_ns
FROM   {s}schedules s
LEFT   JOIN {s}schedules_state st ON st.schedule_id = s.schedule_id
WHERE  st.schedule_id IS NULL OR st.namespace_id <> s.namespace_id
UNION  ALL
SELECT 'schedule-state', st.schedule_id, NULL, st.namespace_id
FROM   {s}schedules_state st
WHERE  NOT EXISTS (SELECT 1 FROM {s}schedules s WHERE s.schedule_id = st.schedule_id);

-- ---------------------------------------------------------------------------------------------
-- 24. a job runs a definition of its own namespace       [any time]
-- ---------------------------------------------------------------------------------------------
-- A definition belongs to one namespace, and no key holds a job's `definition_id` to it. An enqueue looks the
-- definition up inside the job's namespace and a schedule's firing carries the schedule's own pair, so a job under
-- another namespace's definition would run by that namespace's policy.
SELECT 'definition-namespace' AS check_name, j.job_id, j.namespace_id AS job_ns, d.namespace_id AS definition_ns
FROM   {s}jobs j
LEFT   JOIN {s}definitions d ON d.definition_id = j.definition_id
WHERE  d.definition_id IS NULL OR d.namespace_id <> j.namespace_id;
