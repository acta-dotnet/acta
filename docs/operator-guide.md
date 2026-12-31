# Operator guide

Running Acta: day-2 operations first, then the production guide, alerting, failure modes, troubleshooting, and SQL recipes.
Writing jobs is the [developer guide](./developer-guide.md).

Day-2 operations.
The operator surface is the `IJobs` facade for per-job controls and read-only list APIs (optionally surfaced by the embedded dashboard package), and plain SQL against the ledger for everything else diagnostic.
Queries below are Postgres-flavored against the `acta` schema; on SQL Server bracket the identifiers and swap the interval arithmetic (`DATEADD`), and on SQLite write `acta_` for `acta.`, since SQLite has no schemas and the schema is the prefix of each view's name in the database file.
A SQLite view shows its `_utc` columns as ISO 8601 UTC text (`2026-11-08T09:30:00.123Z`), which sorts in time order and compares against `strftime('%Y-%m-%dT%H:%M:%fZ', 'now', '-1 hour')`; the ledger tables keep Unix epoch milliseconds.
A stored instant holds microseconds on PostgreSQL and milliseconds on SQL Server and SQLite, except `retention_until_utc` on SQL Server, which holds whole seconds.

The job's `jobs_state` row stores current state.
Job events explain transitions.
Use the CLI, API, dashboard, or a SQL query over the events timeline to find why.

Curated operator views cover the common read paths: `acta.jobs_view`, `acta.events_view`, `acta.checkpoints_view`, `acta.steps_view`, `acta.schedules_view`, `acta.alerts_view`, `acta.workers_view`, `acta.definitions_view`, `acta.calendars_view`, and `acta.tags_view`.
The views are the supported read surface.
From 1.0 a view column is renamed or removed only in a major release, and any release may add one, so name the columns you select.
Storage tables are not a compatibility contract.
Runtime code does not depend on the views; they ship inside the migrations like a routine.

Reference docs: [`data-model.md`](./reference/data-model.md) (every table and column), [`code-families.md`](./reference/code-families.md) (every status / reason / event code), [`conformance-contracts.md`](./reference/conformance-contracts.md) (the tested guarantees).

## Status quick reference

Live statuses: `Ready = 10`, `Blocked = 15` (a laned job waiting behind its lane's head), `Suspended = 20`, `Paused = 30`, `Idle = 40` (a permanent job between firings), `Executing = 50`.
Terminal statuses follow the band rule: `100` is success (`Succeeded`), `200+` is unsuccessful (`Failed = 200`, `Cancelled = 220`).
The reason for a transition lives on `events`, not on the `jobs_state` row.

Workers use the same bands: `Active = 10`, `Draining = 80` (stopped polling, finishing in-flight), `Stopped = 100`, `Dead = 200`.

## How a worker ended

There are exactly two ways a worker process ends, and the terminal status names which one:

| Status | What happened | Event |
|---|---|---|
| `Stopped = 100` | Exited cleanly through SIGTERM / `IHostedService.StopAsync` | `worker.stopped` (48) |
| `Dead = 200` | Heartbeat went stale past the liveness window, or on SQLite its process had ended when a worker of the same namespace started on the same machine; crash recovery flipped it | `worker.died` (46) |

A clean stop drains.
The worker stops claiming, is stamped `Draining`, and lets its running handlers finish; when the last one lands it is stamped `Stopped`.
The host bounds that wait with `HostOptions.ShutdownTimeout`.
A handler still running when it passes has its token cancelled and the process exits without a completion for it, so the job keeps its lease until the lease lapses, and crash recovery then reclaims it and charges the attempt (`lease-expired`).
Give a host whose handlers run longer than the shutdown timeout a longer one, and have such handlers honour their token.
In a web host the dashboard and the HTTP API stop before the worker, so only another process reading the database sees `Draining`.

On a terminal worker, `modified_at_utc` is the instant it ended: both transitions stamp it.
Crash recovery stamps it again when it reclaims a job the worker still leased, because that writes an event naming the worker.
A worker killed outright never reaches the clean path, so it stays `Active`, or `Draining` if the kill landed mid-drain, until recovery marks it `Dead` - which is why a kill and a crash are indistinguishable here, and correctly so.
On SQLite, where one process owns the file, that wait ends at the next start when crash recovery is on: a worker starting in the namespace on the same machine marks `Dead` each worker there whose process has ended (no process has its id, or the one that has it started after the worker), lapses the leases, locks, and concurrency slots of its jobs, and runs a recovery pass, so they run again within the start; each such job's `job.execution-orphaned` carries the reason `process-ended`, however long the host was down, and `lease-expired` is the reclaim of a job whose worker no start released.
A worker cut off by a database outage longer than `WorkerDeadAfter` is marked `Dead` too, and its first heartbeat after the outage makes it `Active` again and records `worker.started`, so every `worker.died` of a worker that lived on has a start after it.

```sql
-- Workers that died in the last hour, and how long they had been running.
SELECT worker_id, host_name, deployment_version, created_at_utc, modified_at_utc
  FROM acta.workers_view
 WHERE worker_status_code = 200 AND modified_at_utc > now() - interval '1 hour'
 ORDER BY modified_at_utc DESC;
```

The same rows are readable through `IJobs.Workers.ListAsync`, filtered with `new ListWorkersQuery(Status: WorkerStatus.Dead)`.

## Common queries

Read freely: the views exist for it.
Repair through the control verbs, not through UPDATE; the `ledgers` row is the one row Acta leaves to a hand edit ([Describe The Ledger](#describe-the-ledger)).
The schema's own checks guard row *shape* (lease all-or-nothing, paired payload formats, non-negative counters), but they cannot guard *history*: the runtime fences every mutation on version counters and lease ownership, so a hand-edited `version`, `execution_number`, or lease column produces a row the engine either refuses to touch or mistakes for another worker's, with no constraint to stop you.
Every control verb (restart, cancel, reschedule) makes its change under those fences and records it as an event at every recording level; a manual UPDATE does neither.

Lanes make a hand edit worse.
Setting a laned job back to Ready, or a Blocked job to Ready, puts two jobs of one lane in flight, and no repair can take that back.
Setting a lane's head to a terminal status by hand releases nobody: the recovery sweep finds such a stranded lane and releases its next job, with a `job.resumed` event whose details carry the reason `lane-repaired`.
Each pass visits a bounded share of the namespace's lanes, so a large namespace can take several passes.
Restart a laned job with the restart verb, which reactivates it under the lane lock and runs it right after the current head.

In SQL a ref is the UUID between `job_` and any `@`, since no stored ref carries the `@` and the ledger name a [named ledger](#ledger-identity) prints: `job_01a14f4e954e7bf68ac609f3fcad8e3d` is `01a14f4e-954e-7bf6-8ac6-09f3fcad8e3d`, and that lowercase dashed form matches on every provider.

- PostgreSQL stores a `uuid` and also parses the digits without dashes: `WHERE job_ref = '01a14f4e954e7bf68ac609f3fcad8e3d'`.
- SQL Server stores a `uniqueidentifier`, shows it in uppercase, and fails to convert a literal without dashes: `WHERE job_ref = '01A14F4E-954E-7BF6-8AC6-09F3FCAD8E3D'`.
- SQLite stores the lowercase dashed text and compares it exactly, so any other spelling matches nothing: `WHERE job_ref = '01a14f4e-954e-7bf6-8ac6-09f3fcad8e3d'`.

```sql
-- One job, by public ref, written as above.
SELECT * FROM acta.jobs_view WHERE job_ref = :job_ref;

-- One job, by internal id (engine identity; SQL joins and an attempt's log scope, ActaJobId, use it).
SELECT * FROM acta.jobs_view WHERE job_id = :job_id;

-- By idempotency key (root jobs; children are keyed per parent instead).
SELECT * FROM acta.jobs_view
 WHERE namespace_name = 'billing' AND idempotency_key = :key AND parent_job_id IS NULL;

-- Failures in the last 24 hours, newest first.
SELECT job_id, job_ref, namespace_name, definition_name, failure_count, modified_at_utc
  FROM acta.jobs_view
 WHERE job_status = 'failed' AND modified_at_utc > now() - interval '24 hours'
 ORDER BY modified_at_utc DESC;

-- Queue depth: claimable backlog per namespace.
SELECT namespace_name, COUNT(*) AS ready
  FROM acta.jobs_view
 WHERE job_status = 'ready'
 GROUP BY namespace_name;

-- One tenant's work, by the tenant name the caller enqueued with (names fold lowercase).
SELECT job_id, job_ref, namespace_name, definition_name, job_status
  FROM acta.jobs_view
 WHERE tenant_name = :tenant_name;

-- Backlog per tenant, busiest first. Untenanted work groups under NULL.
SELECT tenant_name, COUNT(*) AS ready
  FROM acta.jobs_view
 WHERE job_status = 'ready'
 GROUP BY tenant_name
 ORDER BY ready DESC;

-- In-flight work and who holds it.
SELECT job_id, job_status, leased_by_worker_id, leased_by_worker_host_name, lease_expires_at_utc
  FROM acta.jobs_view
 WHERE job_status = 'executing';

-- Children of a parent.
SELECT job_id, job_ref, idempotency_key, job_status
  FROM acta.jobs_view
 WHERE parent_job_id = :job_id;

-- Suspended jobs and the signals they wait on.
SELECT c.job_id, c.job_ref, c.checkpoint_name, c.checkpoint_status, c.value_format, c.value_text
  FROM acta.checkpoints_view c
  JOIN acta.jobs_view j ON j.job_id = c.job_id
 WHERE j.job_status = 'suspended' AND c.checkpoint_kind = 'signal';

-- The steps of a job: which named steps ran and their outcome.
SELECT step_name, step_status, failure_message
  FROM acta.steps_view WHERE job_id = :job_id ORDER BY step_name;

-- Durable sleep timers for a job: when each named wait is due.
SELECT checkpoint_name, checkpoint_status, due_at_utc
  FROM acta.checkpoints_view
 WHERE job_id = :job_id AND checkpoint_kind = 'timer'
 ORDER BY due_at_utc;

-- Jobs carrying an exact tag, optionally narrowed by its preserved value.
SELECT t.entity_id AS job_id, j.job_status, t.tag_name, t.tag_value
  FROM acta.tags_view t JOIN acta.jobs_view j ON j.job_id = t.entity_id
 WHERE t.entity = 'job' AND j.namespace_name = :ns
   AND t.tag_name = :tag_name AND t.tag_value = :tag_value;
```

The reason for a transition lives on the `events` timeline (and per-step on `steps`); the `jobs_state` row carries status only.

## Control verbs

All per-job actions go through `IJobs` (or your own endpoint that wraps it), which records the actor and reason on the verb's event.
Over HTTP the actor is the authenticated caller's name, never a request field; on the [CLI](#built-in-control-cli) it is `--actor <name>`, or the operating system's user name without it; a C# caller names it once, with `jobs.As(...)`.

```csharp
// Address the job by its public ref: what dashboards, logs and clients hold, one word that is unique
// across namespaces. The handle an enqueue answered passes the same way.
var job = JobRef.Parse("job_01a14f4e954e7bf68ac609f3fcad8e3d");

await jobs.CancelAsync(job, "superseded by order-9");  // cascades to non-terminal descendants
await jobs.PauseAsync(job);                             // hold a not-yet-running job
await jobs.ResumeAsync(job);                            // Paused -> Ready at its kept next run (now if it was Suspended), or Idle for a permanent job with no firing outstanding
await jobs.RestartAsync(job);                           // resets failure budget + retention and Failed steps, runs now
await jobs.RaiseSignalAsync(job, "approval", payload);  // releases a Suspended WaitSignalAsync
await jobs.RescheduleAsync(job, inTwoHours);             // move a waiting job's next run (re-arms Ready)
await jobs.RescheduleAsync(job);                         // run now: an idle permanent job takes a manual firing
await jobs.ReprioritizeAsync(job, JobPriority.High); // change claim priority in place

await jobs.As("alice").CancelAsync(job, "Duplicate order"); // the cancel's event names alice as its actor
```

`jobs.As("alice")` is the same operations acting as that operator.
The answer holds the name: every verb called on it, on its groups (`jobs.As("alice").Tenants.SuspendAsync("acme")`) and on a handle it gives out records it, so an endpoint of your own names its caller once.
`jobs` itself is left as it was, and a verb called on it records no actor.
`As` cuts the name to 128 characters, reads a blank one as none, and refuses one that holds a control character.

Cancel of a parent cancels the whole non-terminal subtree (descendants carry reason `parent-cancelled`); every other verb acts on the one job it names, so a pause or a resume does not reach a child.
A cancel ends the job where it stands and gives its handler no later turn, so work that must follow a cancel (closing the books, a compensation) is started by the code that cancels, for example an endpoint that cancels and then enqueues it.
Restart leaves a terminal row's history intact and re-arms the same id; there is never a replacement row.
Reschedule applies to Paused/Suspended/Ready/Blocked rows and re-arms them Ready, or Blocked behind their lane, and gives an Idle permanent job a manual firing.
No verb deletes a job: cancel it, and [retention](#retention) deletes it once it is finished and due.
Every verb returns Applied / Rejected / NotFound rather than throwing on an illegal transition, and a pause of a Paused job or a cancel of a Cancelled one returns AlreadyInState.

Cancel, pause, resume, restart, reschedule, reprioritize, and an input update also take an optional `expectedVersion` after the reason.
Left null, the verb writes unconditionally, which is what an operator acting on a moving job wants.
Pass the `Version` from a `GetJobResponse` (or from a previous control result) and the write becomes a compare-and-set: a row that changed underneath you answers `VersionConflict` with its current version instead of overwriting someone else's decision.

### Schedule controls

A schedule has verbs of its own, addressed by path through `jobs.Schedules` and `/schedules/{jobNamespace}/{jobName}/{scheduleName}`: trigger, pause, resume, and preview.
Trigger now, misfire catch-up, normal cursor movement, and historical backfill are deliberately different operations; [trigger, pause, resume, and preview](./scheduling.md#trigger-pause-resume-and-preview) says what each verb does, which job an applied trigger answers, and where a schedule's events are read.

### What each verb does from each status

Read from the provider routines, not from intent.
Every verb answers one of three ways: **applied** (`200`), **rejected** (`409`, the job exists but its status forbids the transition), or **not found** (`404`); a verb given an `expectedVersion` has a fourth, **version conflict** (`409`, the row moved since you read it), and nothing is written.
A pause of a Paused job and a cancel of a Cancelled one answer **already in state** (`200`) and write nothing to the job.
Every answer carries the same body, so a client reads `action`, the resulting `status`, and the row's `version` without special-casing the code.

`R` Ready · `B` Blocked · `S` Suspended · `P` Paused · `I` Idle · `X` Executing · `✓` Succeeded · `F` Failed · `C` Cancelled.
**A** applied, **=** already in state, **409** rejected.

| Verb | R | B | S | P | I | X | ✓ | F | C | Result on applied |
|---|---|---|---|---|---|---|---|---|---|---|
| `pause` | A | A | A | = | A | 409 | 409 | 409 | 409 | Paused |
| `resume` | 409 | 409 | 409 | A | 409 | 409 | 409 | 409 | 409 | Ready at the next run time it kept, or now when that has passed or the job was paused while Suspended on a signal or child wait, so its handler sees a signal raised meanwhile; or Blocked behind its lane; a permanent job with no firing outstanding returns to Idle |
| `restart` | A | A | A | A | A | 409 | A | A | A | Ready, or Blocked behind its lane, or Idle for a permanent job; failure budget, retention, and Failed steps reset, and the expired wait that ended the job is cleared |
| `cancel` | A | A | A | A | A | A | 409 | 409 | = | Cancelled, cascading to non-terminal descendants |
| `reschedule` | A | A | A | A | A | 409 | 409 | 409 | 409 | Ready at the new instant, or Blocked behind its lane; an Idle permanent job takes a manual firing |
| `reprioritize` | A | A | A | A | A | A | 409 | 409 | 409 | Priority changed, status untouched |
| `input` (update) | A | A | A | A | A | 409 | A | A | A | Input replaced, format round-tripped |
| `signal` | A | A | A | A | A | A | 409 | 409 | 409 | Signal set; a Suspended job that waits on it goes Ready, and one that waits on something else stays Suspended. A repeat with the same value answers already in state, on a finished job too; another value, or a raise after the wait expired, is rejected |

Repeating a verb is a no-op only where the table says so.
**`pause` and `cancel` are idempotent**: a Paused job stays Paused and a Cancelled job stays Cancelled, answered already in state with no event and the version unchanged.
**`resume` is not**: it accepts only Paused, so resuming an already-running job is a 409 rather than a silent success.
That asymmetry is deliberate - pausing twice expresses the same intent, resuming something that was never paused does not.
A repeat cancel still walks the job's descendants, so it finishes a walk a crash cut short.
The dashboard offers that repeat as **Cancel remaining descendants**, on a Cancelled job that may still have a descendant running, and sends the version its page read, so a job restarted in the meantime answers a version conflict and is left alone.

Rules the table cannot show:

- **`cancel` on an Executing job** marks the row Cancelled and cancels the running attempt's token; the handler still has to return.
  The row is terminal before the process notices: the worker that runs the attempt cancels the token at its next heartbeat, within `HeartbeatInterval`.
- **`signal` on a Paused job** records the signal and leaves the job Paused.
  The signal is not lost; it is waiting for a `resume`.
- **`input` on a terminal job is allowed**, which looks odd until you want it: update the input of a failed job, then `restart` it, and the restarted handler reads the new input.
  Only Executing rejects, because that is the state where a worker may already have read the payload, and a job that stored no input has nothing to update.
  A restart keeps every step that succeeded, so those steps return what they computed from the old input.
  The update takes `expectedVersion` like the other verbs and moves the version, as a deploy that changes a permanent job's input does.
- **`restart` has four more refusals.**
  A finished laned job is not restarted while an unfinished ancestor or descendant sits in its lane, a permanent job whose firing is still outstanding is not restarted around it, a finished per-occurrence root is not restarted into a schedule that is full or gone, and a job past its Strict deadline is not restarted at all, since admission would cancel it again: a new job is the way to try again.
  A restarted or resumed permanent job with no firing outstanding returns to `Idle`, where the next due schedule admits it; it does not run now.

"Try it again" means one of four things, and each has its own call:

| Meaning | Call |
| --- | --- |
| Retry under the job's own policy | None: the policy retries a failed attempt by itself. `reschedule` brings a waiting retry forward, and `restart` gives a Failed job a new budget. |
| Run again, keeping what already ran | `restart`: succeeded steps, signals, variables and children stay; failed steps run again, and the expired wait that ended the job waits again under a fresh bound, unless an instant bounded it, which it meets again at once. |
| New work from a changed input | A new job, enqueued under a new idempotency key (`send-invoice:77.r2`) with the old job's correlation key, so every revision is found together. Its steps and children start fresh. |
| Settle an interrupted external call first | An at-most-once step hands its handler the interrupted state to reconcile; `restart` runs again an at-most-once step that is stored `failed`, and never one that is `interrupted` or still started (`pending`), which is where a body that threw `OutcomeUnknownException`, bare or inside another exception, leaves its step. |

A restart of a parent leaves its failed children failed.
The parent's handler decides what a failed child means: fail with it, compensate, or enqueue a replacement child under a new name.

## Tenant and namespace administration

Tenants and namespaces carry an operator-controlled status: `active` resolves at enqueue, `suspended` withdraws admission.
Tenant suspension is admission control, not work closure: new enqueues naming the tenant name are rejected once the suspend has committed, while jobs already admitted keep running and a running workflow may still create children that inherit the suspended tenant (an inherited tenant id carries no key to re-check).
Namespace suspension also holds the namespace's schedules: nothing is admitted into it, by the admitter, a manual trigger, or a permanent job's Run now, and on resume the misfire policy decides the missed window as it does after downtime.
That reaches the namespace's own system jobs, so its alert projection, retention and outbox relay stop firing until the resume.
A running job's child start into it is admitted, since a child is the work of a parent already admitted; only a new root is refused.
An outbox row bound for it waits for the resume when the suspended namespace's own relay would have moved it; a relay that still runs elsewhere refuses the row, and once its retries run out quarantines it, to be requeued by hand.
The jobs the namespace already holds, Ready or waiting on a retry, are still claimed and run.
Suspension is reversible and status-only.

```csharp
await jobs.Tenants.SuspendAsync("cust-4711", "billing hold");
await jobs.Tenants.ResumeAsync("cust-4711");
await jobs.Tenants.UpdateAsync("cust-4711", displayName: "ACME Corp", description: null, expectedVersion: version);
await jobs.Namespaces.SuspendAsync("billing", "incident 1042");
await jobs.Namespaces.ResumeAsync("billing");
await jobs.Namespaces.UpdateAsync("billing", ownerTeam: "payments", description: null, expectedVersion: version);
```

Suspend/resume are idempotent (already-in-state succeeds as a no-op, reported as already-in-state, with no event); metadata updates are version-CAS guarded, a stale `version` returns a conflict with the current row state instead of writing.
Tenant metadata is `displayName` + `description`; namespace metadata is `ownerTeam` + `description` (namespaces have no display name).
Null clears a field.
A namespace value the build declares (`w.OwnerTeam`, `w.Description`) is the build's, and every deploy rewrites it; one the build does not declare is the operator's and survives every deploy.
The seeded `sys` namespace cannot be suspended or edited.
Every applied transition is audited on the events timeline (`namespace.resumed`, `namespace.suspended` and `namespace.updated`, 29 to 31; `tenant.resumed`, `tenant.suspended` and `tenant.updated`, 43 to 45); tenant events land on the seeded `sys` namespace, namespace events on the namespace itself.

A tenant is registered with `ITenants.RegisterAsync(tenantName, displayName, description)` or `POST /tenants`; an enqueue that names an unregistered tenant is refused.
Registering a name again leaves the tenant as it is: the answer is 200 both times, and its `action` is `applied` for a tenant the call created and `already-in-state` for one that was there.

Over HTTP the same verbs are control-gated (`EnableControls` + confirmation): `POST /tenants`, `POST /tenants/{tenantName}/suspend|resume`, `PUT /tenants/{tenantName}`, `POST /namespaces/{name}/suspend|resume`, `PUT /namespaces/{name}`.
A `PUT` replaces the metadata whole, so a field it leaves out is cleared.
Reads are ungated unless `RequirePermissions` is on, where they need `acta.read`.
`GET /tenants` pages the catalog and `GET /tenants/{tenantName}` is the point read (`ITenants.GetAsync` in code); `GET /namespaces` and `GET /namespaces/{name}` do the same for namespaces (`INamespaces.GetAsync` in code).

An enqueue that trips a tenant or namespace guard throws a typed `EnqueueRejectedException` whose `Reason` is machine-readable: `NamespaceSuspended`, `TenantSuspended`, `TenantUnknown`, `TenantRequired` / `TenantForbidden` (the definition's `TenantRequirement` policy), and `TenantMismatch` (a child named a different tenant than its parent without the explicit override), `RouteUnknown` (no definition by that namespace and name), `DefinitionRetired`, `AncestorLane` (a child in the lane of an unfinished ancestor), `LaneIsolation` (a laned enqueue inside a caller transaction whose isolation reads a snapshot older than the lane lock), and `ParentUnavailable` (a child whose parent does not exist or has finished).
Guard-wrapped HTTP handlers map it to 409 with the reason in the ProblemDetails `reasonCode`, kebab-case (`route-unknown`).
The same guards apply when the external outbox relays a record: a record that trips one (for example a Required definition staged without a tenant) lands in the outbox failure path instead of enqueuing.

## Built-in control CLI

Call `j.AddCli()` inside `AddActa(...)` so an Acta host doubles as a control CLI: `<app> jobs <verb>` runs the verb against the database and exits, starting no worker; only `migrate` changes the schema ([Migration ownership](#migration-ownership)), and `deploy` and `migrate` write the host's job definitions and schedules ([Deploying jobs](#deploying-jobs)).
Without `AddCli()` the same command line starts the workers, and the host logs a warning that names the verb it ignored.
When enabled, `jobs` comes first, after any host switches such as `--environment Staging`.

```
<app> jobs help
<app> jobs info    <job-ref|idempotency-key|id:n>
<app> jobs status  <job-ref|idempotency-key|id:n>
<app> jobs input   <job-ref|idempotency-key|id:n>
<app> jobs result  <job-ref|idempotency-key|id:n>
<app> jobs explain <job-ref|idempotency-key|id:n>
<app> jobs events  <job-ref|idempotency-key|id:n> [--take <n>] [--after <cursor>]
<app> jobs cancel  <job-ref|idempotency-key> [--reason <msg>] [--actor <name>]
<app> jobs pause   <job-ref|idempotency-key> [--reason <msg>] [--actor <name>]
<app> jobs resume  <job-ref|idempotency-key> [--reason <msg>] [--actor <name>]
<app> jobs restart <job-ref|idempotency-key> [--reason <msg>] [--actor <name>]
<app> jobs signal  <job-ref|idempotency-key> <name> [--value <json>] [--actor <name>]
<app> jobs clear-signal <job-ref|idempotency-key> <name> [--actor <name>]
<app> jobs debug   <job-ref|idempotency-key> [--break] [--actor <name>]
<app> jobs enqueue <ns>/<job> [--input <json>] --key <key> [--tenant <tenant>] [--json]
<app> jobs schedule list [--ns <ns>] [--job <job>] [--origin declared|dynamic] [--tenant <tenant>] [--all] [--take <n>] [--after <cursor>]
<app> jobs schedule get    <ns>/<job>/<name>
<app> jobs schedule upsert <ns>/<job>/<name> --expression <expression>|--calendar <calendar> [--tz <zone>] [--misfire <strategy>]
    [--max-outstanding <n>] [--full wait|skip] [--expire-after <duration>] [--expire-action continue|pause] [--availability <calendar>]
    [--start <utc>] [--end <utc>] [--tenant <tenant>] [--input <json>] [--description <text>] [--reason <msg>] [--actor <name>]
<app> jobs schedule remove <ns>/<job>/<name> [--reason <msg>] [--actor <name>]
<app> jobs schedule trigger <ns>/<job>/<name> [--reason <msg>] [--actor <name>]
<app> jobs schedule preview <ns>/<job>/<name> [--from <instant>] [--count <n>] [--json]
<app> jobs sequence list [--prefix <text>] [--take <n>] [--after <cursor>] [--json]
<app> jobs sequence get <name> [--json]
<app> jobs sequence ensure <name> --at-least <n> [--json]
<app> jobs deploy  [--dry-run] [--force] [--json]
<app> jobs migrate [--force] [--json]
```

A `job_...` target is a job ref, bare or addressed (`job_...@eu`), `id:<n>` the internal id, and any other target, a bare integer included, an idempotency key; a job ref followed by `@` and anything but a ledger name exits 64, and so does an address the database's ledger does not answer to.
`id:<n>` is for reads (`info`, `status`, `input`, `result`, `explain`, `events`), and a control (`cancel`, `pause`, `resume`, `restart`, `signal`, `clear-signal`, `debug`) given one exits 64, since an internal id names a job in any namespace.
A key is looked up in every namespace the application registers, and a target `<ns>/<job>`, such as `shop/nightly-sync`, names the permanent job of that scheduled definition as well.
When that finds one job, the verb acts on it; when it finds several, the verb prints each one's ref, does nothing and exits 64.
Any read or control given no target exits 64.
`--ns <ns>` reads the target as an idempotency key in that namespace alone, and an application that registers no namespace needs it; `--json` prints JSON.
A control records `--actor <name>` as the actor on its event, and the operating system's user name without it (`debug` on the restart or the manual firing it makes, its only event); a read, `enqueue`, `deploy` or `migrate` given `--actor` exits 64.

On SQLite a read opens the database file read-only, so a read of a file `migrate` has not provisioned creates nothing and prints ``not provisioned; run `<app> jobs migrate` `` to stderr, exiting 1.
A file an earlier run left empty answers the same.

`explain` is where to start for any stuck, waiting, or failed job: it reads the job's status, lease, worker, newest 50 steps, checkpoints, and latest reason in one statement and says what happened and what to do next.
It cannot know what your code or an external system did.

`input` and `result` print a stored payload and nothing else, a JSON one as its text, so it pipes into another tool, and any other format as base64.
`input` prints what the job was enqueued with, or last updated to.
A job that has none prints `(no input)` or `(no result)`, with `--json` too.

`enqueue` starts one job of a definition, and prints its ref and `inserted`.
It first reads `--input` through the job's own JSON serializer, as the handler's worker will, and refuses with 64 what that cannot read: malformed JSON, a value of the wrong type, a missing required member, and a name the input type does not have, which a worker would skip and leave at its default.
A type with a JSON converter of its own is read as that converter reads it, which may skip such a name.
The input is stored as typed.
A job whose definition this process does not declare, and any job of an application with a JSON serializer of its own, is enqueued unchecked, and stderr says so.
A job whose input is not JSON is refused.
A job that takes no input is enqueued without `--input`; one given is stored as `POST /jobs` stores it, and its handler never sees it.
`--key` is the idempotency key, and it is required so that a command run twice enqueues one job: a key a job already has prints that job's ref and `deduplicated`, exits 0, and stores nothing of the new input, and where that job belongs to another tenant than `--tenant` names, the enqueue is refused.
An enqueue records no actor, here as over HTTP.

`schedule list` and `schedule get` end with the ref of the permanent job a schedule fires, the one ref no enqueue ever answered; a schedule that enqueues a new job for each occurrence has none.

`schedule trigger` runs a schedule's job now: it fires the schedule once, leaves its cadence as it is, and prints the ref of the job it made ready, the permanent job or a new one, for a worker to run.
[Trigger now](./scheduling.md#trigger-now) says when it is rejected, and that a repeated call fires a per-occurrence schedule again.
`restart` does not run a permanent job: it leaves the job `Idle` until its next firing.

`schedule preview` prints when a schedule fires next, for example across a clock change: each line is one firing, first in the schedule's own time zone with its offset, then in UTC.
It prints ten firings after now; `--count` asks for another number, up to 50, and `--from 2027-03-26T00:00:00Z` starts after that instant, read as UTC when it has no offset.
It only reads, and a paused schedule previews as an active one does.

`sequence list` prints each [sequence](./developer-guide.md#sequence-numbers) and the number it stands at, by name, `--prefix invoice.` only those whose names start that way, and `sequence get invoice` prints one.
A list prints 50 sequences, or as many as `--take` asks for, up to 100, and ends with a `next-cursor:` line when there are more; `--after` with that cursor prints the next page.
Both only read, and take no number.
`sequence ensure invoice --at-least 104283` brings a sequence to at least that number, storing one that does not exist, so the next take answers 104284, and prints the number it stands at.
It never lowers a sequence: one that already stands at the number or above it is left alone, and the verb exits 0.
It writes no event, so it takes no `--reason` and no `--actor`.

`debug` resets the job to Ready with restart semantics, claims exactly it, and runs the handler in this process, so a breakpoint in the handler stops it; leases keep renewing while it is stopped.
A live worker can take the job first, and an Executing job is refused.
An `Idle` permanent job, which a restart would leave `Idle`, gets a manual firing instead, whatever the state of its schedules: `firing: manual` in the output says so, and the handler finds `ctx.TriggeringSchedules` empty.
When the job was fired meanwhile, or a worker takes that firing first, `debug` exits 1 and fires nothing more; where the job is due again by then, it runs that firing, and the output has no `firing: manual`.
`--break` raises the debugger at the handler.

| Exit code | Meaning |
|------|--------------------------------------|
| 0    | Applied, already in state (a `pause` of a paused job, a `cancel` of a cancelled one, a `signal` repeated with its value, an `enqueue` whose key a job already has), found, migrated, or debug run succeeded |
| 1    | Rejected, an `enqueue` for an unknown job or tenant included, handler failed, migration failed, deploy refused for contract drift (or a dry run that would be), database not provisioned, or a host configured for a ledger name this database's ledger does not answer to |
| 2    | Job, schedule or sequence not found  |
| 64   | Usage error, a target addressed to another ledger and an `enqueue` input the job cannot read included |
| 130  | Cancelled (Ctrl-C)                    |

## HTTP API and dashboard

`Acta.AspNetCore` serves the operator API over HTTP, and `Acta.Dashboard` serves the embedded dashboard beside it.
`MapActa` from `Acta.Dashboard` maps the dashboard at its pattern and the API under `{pattern}/api/v1`; `MapActaApi` from `Acta.AspNetCore` maps the API alone.
Call `MapActa` or `MapActaApi` for a mount, never both, or the API is mapped twice.

```csharp
app.MapActa("/acta", options =>
{
    options.LocalOnly = false;
    options.ConfigureEndpoints = group => group.RequireAuthorization("ActaOperators");
});
```

- **Local only by default.**
  Remote requests answer 403.
  A local request, one from loopback, from the machine's own address, or with no remote address at all, as on a Unix socket, must also address `localhost` or an IP.
  To expose it, set `LocalOnly = false` and either turn on [permissions](#permissions) or require your own authorization through `ConfigureEndpoints`, either of which covers the page, its assets, and the API; without one startup throws unless `Advanced.UnsafeAllowAnonymousRemoteAccess = true`.
  Short of permissions or that acknowledgment, the guard stays on every endpoint that carries no authorization, so an empty `ConfigureEndpoints` hook, or one that adds `AllowAnonymous`, still answers a remote request 403; `RequireAuthorization` from a parent group counts.
  A fallback policy does not count, because the framework refuses to serve an endpoint that requires authorization when the authorization middleware is missing and makes no such check for a fallback policy.
  Neither package ships authentication, and CORS is not authorization.
- **Reads expose payloads.**
  Anyone who can read can see every job's input, result, and checkpoint values: `GET /jobs/{jobRef}/input`, `/result` and `/checkpoints/{checkpointKind}/{checkpointName}/value` each serve one payload whole as the body.
  The job read, the job detail and the checkpoint list state each payload's format and size and carry no body.
  Treat read access as access to every payload in the ledger.
- **Controls are opt-in.**
  `EnableControls = true` turns on every route that writes: the job controls, enqueue, the input update, signals, the schedule controls, definition overrides and retire, tenant and namespace changes, the alert and outbox controls, calendar changes, and tag writes.
  While it is off, each of them answers 403 with a problem whose detail names `EnableControls`, after the local-only guard and the permission check.
  Each control request must be confirmed by the header `X-Acta-Control: true`, a JSON content type, or a `Bearer` authorization header, none of which a page on another origin can send without a CORS preflight; a call with none of them answers 400.
  It is a guard against cross-site requests, not authentication.
  `Advanced.ControlConfirmationHeaderName` renames the header, and mapping throws for an empty name or one of the five CORS-safelisted request headers (`Accept`, `Accept-Language`, `Content-Language`, `Content-Type`, `Range`), which any page may send without a preflight.
  A control's outcome is the `action` of its response body under a status that matches it: 200 for `applied`, and for `already-in-state` where the target already was as asked; 404 for `not-found`; and 409 for `rejected` or `version-conflict`.
  Two kinds of control answer otherwise: `POST /jobs`, `PUT /schedules/{jobNamespace}/{jobName}/{scheduleName}`, and calendar draft saves answer 201 when inserting a new record and 200 when updating or matching an existing one (with a refused enqueue answering a 409 problem document whose `reasonCode` says why); the outbox requeue and discard answer 202 `accepted`, since the next relay pass applies them.
  Problem details are kept for malformed input, authorization, and faults.
- **Jobs are addressed by ref** (`/acta/api/v1/jobs/{jobRef}`) or by idempotency key (`/jobs/by-idempotency-key?jobNamespace=&idempotencyKey=`).
  A ref, of a job, a worker or an alert, is taken bare or addressed.
  One addressed to a ledger the database is not, such as `job_...@eu` where the ledger is not named `eu`, is refused before it is used, reads and controls alike: a 400 whose `reasonCode` is `ledger-mismatch`.
  A dashboard link addressed to another ledger the host lists opens on that ledger; for a ledger the host does not list, the job, worker or alert page shows that refusal's `detail` sentence, with nothing to retry.
- **A request names its ledger.**
  A host whose ledger has a name answers a request only when its `X-Acta-Ledger` header names a ledger, and answers 400 with `reasonCode` `ledger-required` without it.
  Naming a ledger therefore makes its callers send the header.
  For the host's own name the host answers.
  For a ledger an `AddLedger` line reaches with `UseApi`, the host first makes every check it makes for its own ledger (the permission, asked of the host's policy with the header as the request sent it, controls enabled, the confirmation), then sends the request on to that ledger's API and answers with its answer, marked `X-Acta-Ledger` with the ledger's name; that ledger checks the request again.
  Any other name answers 400 with `ledger-mismatch`, and a ledger that does not answer, or answers with a redirect, 502 with `ledger-unreachable`.
  `GET /ledgers` lists the ledgers the host answers for and `GET /capabilities` with no header answers for the host; neither needs the header.
  A ledger with no name takes no header and refuses one.
- **The caller's credential goes to every ledger the host reaches.**
  What is sent on is the method, the path from `/v1` and the query as received, the body, and the `Content-Type`, `Accept`, `Authorization`, `X-Acta-Ledger` and confirmation headers: no cookie and no other header.
  One fleet is therefore one trust domain, and a `UseApi` URL names a host you would hand the caller's token to; `http` is accepted for a network that encrypts underneath.
  Where the caller's `Authorization` header is not what the other ledger takes, as behind a cookie sign-in, `ConfigureLedgerRequest` sets the credential on each request before it is sent.
  The ledger records as actor whoever its own authentication says the caller is.
  Use one confirmation header name across the fleet, since the host sends on the header it checked.
  The body ceiling that applies is the storing ledger's.
  A ledger the host reaches over loopback, as two processes on one machine do at `localhost`, sees each such request as a local one, so with no authorization of its own it rests on the host's check alone: give it `RequirePermissions` as well.
- **A hub has no database.**
  A host whose `AddActa` selects no provider and whose `AddLedger` lines each give an API URL serves the dashboard and the API over those ledgers alone.
  It requires `X-Acta-Ledger` on every route but `GET /ledgers` and `GET /capabilities`, as a named ledger does, lists its lines, and answers its own capabilities with `provider`, `schema` and `ledger` null.
  It runs no worker, and a `jobs` verb on it prints one line and exits 1.
  With `AddActaScopePolicies`, a caller with a scope for any ledger opens its pages, and the `permissions` of its own capabilities are those the caller holds on every ledger.
- **The dashboard shows every ledger the host lists.**
  With more than one, it opens on Global overview, a row for each ledger with its state and counts, and a list above the namespace list moves the page to one of them; the address then names it as `ledger`.
  The browser talks to the host alone, which sends each request on, so a ledger needs no CORS setting and no address the browser can reach.
  A ledger that does not answer reads `Unreachable`, one that does not accept the caller's credential `No access`, and one whose URL leads to a differently named ledger `Identity mismatch`, each on its own row and screens: none of them raises the dashboard's offline or session notice, which are about the host.
  A control shows only where the host and the ledger both enable controls.
- **An event names its subject by its public identity.**
  `subject` is the ref of a job, a worker or an alert, the name of a namespace or a tenant, or a definition's or a calendar's `{jobNamespace}/{name}` path, as the routes take them; it is null once the subject's row is gone, and `entity` with `entityId` still name it then.
  `eventId` and `entityId` are strings of digits, since a 64-bit id passes what a JavaScript number holds exactly, and the `entityId` filter takes the same digits.
- **A query parameter a route does not declare is refused.**
  It answers 400 naming the parameter, so a mistyped filter never answers an unfiltered list; the OpenAPI document lists each route's parameters.
- **Lists page by cursor.**
  Pass a page's `nextCursor` back as `cursor` until `hasMore` is false; a cursor is tied to its query, and a stale one is rejected.
  Pages default to 50 and cap at 100, and `includeTotal=true` adds `totalCount`; on `GET /events` it needs `jobRef`, or `entity` with `entityId`, and a definition's events and the outbox sources take none.
- **A definition's performance is read from its events.**
  The definition page's Performance panel, and `GET /definitions/{jobNamespace}/{jobName}/performance?fromUtc=&toUtc=&intervalSeconds=` behind it, count the executions in the range that ended in success or in failure and give the p50, p95 and p99 of their durations, for each outcome, over the range and in each interval.
  The route also answers the same percentiles and histograms of how long those executions waited to be claimed (`waitP50Ms`, `waitP95Ms`, `waitP99Ms`, `succeededWaitBins`, `failedWaitBins`), counted over the executions that recorded a wait.
  A duration is one handler invocation as its worker timed it, so a job that waited and resumed counts only the execution that finished it, and a yielded or orphaned execution is not counted.
  The numbers are computed from retained events on each read, so event retention bounds how far back a window reads.
  A read takes the newest executions of its range up to a limit and says when it stopped there (`executionsHasMore`, `oldestAtUtc`).
  A definition that records failures only records a success when it follows a failure or closes an alert, so its succeeded durations are a partial set and the panel gives no failure rate.
  A window that spans a change of the definition's recording level mixes two recordings, which the panel cannot tell: its failure rate is comparable again once the window has passed the change.
  The trend marks each change of the namespace's deployment version in the window.
- `GET /capabilities` reports whether controls are enabled, so a client can hide edit UI, and the ledger this host holds as `ledger` ([Ledger identity](#ledger-identity)).

The [OpenAPI 3.1 document](./reference/openapi.json) and its [OpenAPI 3.0 companion](./reference/openapi-3.0.json) are files in the repository, not routes the app serves: a client is generated from either with standard OpenAPI tools and pointed at your mount's API root.
They list every route below `/acta/api`, the default mount's API root (`/v1/jobs/{jobRef}`), each with its operation's name in camelCase as its id (`getJob`, `pauseJob`, `listJobTags`), declare optional `bearerAuth` and the `X-Acta-Ledger` / confirmation headers, stream raw payload reads (`GET /v1/jobs/{jobRef}/input`, `/result`, and `/checkpoints/.../value`) uniformly as `application/octet-stream` with `X-Acta-Payload-Format`, and model every code family with standard JSON Schema `enum` values.
The `kind` of a move a job explanation suggests is an open plain string whose description lists the values this version writes.
From 1.0.2 the contract under `/v1` changes by addition: a later release adds routes, optional request members, response members, and code values, and never removes or renames one or adds a required member to a request, so the definition overrides update keeps requiring exactly the members it requires at 1.0.2; strict SDKs generated from standard `enum`s should regenerate or tolerate unknown values when upgrading across additive 1.x releases.

### Permissions

`RequirePermissions = true` makes Acta authorize every request against the host's policy named for the operation's permission.
Each route carries its permission in `ActaOperationAttribute`, and the OpenAPI document names it in `x-acta-permission`.
The four permissions, whose names are the constants of `ActaPermissions`:

- `acta.read`: every GET, and the dashboard's pages.
- `acta.enqueue`: `POST /jobs`.
- `acta.control`: acting on one job, schedule, or alert, job tags, and requeueing quarantined outbox rows.
- `acta.admin`: deleting data, changing configuration, suspending or resuming a namespace or tenant, and tag writes on namespaces, tenants, and definitions.

The host defines one policy per permission, and mapping throws when one is missing:

```csharp
builder.Services.AddAuthorization(options =>
{
    options.AddPolicy(ActaPermissions.Read, policy => policy.RequireRole("ActaReader", "ActaOperator", "ActaAdmin"));
    options.AddPolicy(ActaPermissions.Enqueue, policy => policy.RequireRole("ActaOperator", "ActaAdmin"));
    options.AddPolicy(ActaPermissions.Control, policy => policy.RequireRole("ActaOperator", "ActaAdmin"));
    options.AddPolicy(ActaPermissions.Admin, policy => policy.RequireRole("ActaAdmin"));
});

app.MapActa("/acta", options =>
{
    options.LocalOnly = false;
    options.EnableControls = true;
    options.RequirePermissions = true;
});
```

- A call with no credential is challenged by the host's scheme.
  On an API route it answers 401 with no body and the scheme's `WWW-Authenticate` challenge, and Acta's check takes out a redirect, so a cookie scheme never sends a client to its login page; a dashboard page answers as the scheme does, so a cookie scheme sends a browser to sign in.
  A scheme whose challenge writes its own response body, such as OpenID Connect in form-post mode, answers as that scheme writes it, so give API clients a scheme that challenges with a status and headers.
- Authorization the host adds in front of Acta's check, `RequireAuthorization` on the mapped group or a fallback policy, runs first in the host's middleware and answers in its own way, which under a cookie scheme is a redirect to the login page, on an API route too.
  The dashboard follows no redirect: it reads one as the end of its session, as it reads a 401, and asks for a reload, which lands on the sign-in page.
- A caller the policy refuses gets a 403 problem whose detail names the permission.
- `GET /capabilities` answers `permissions`, the ones whose policy this caller satisfies, each probed from the caller's own credential; without `RequirePermissions` it lists all four.
  The dashboard shows a control only to a caller who holds its permission, reads them again when the window regains focus and after a 403, and shows the read-only mark to a caller who holds none that changes anything.
- Acta evaluates the policy in its own endpoint filter, authenticating with the policy's schemes or else the default one, so an `AllowAnonymous` the mapped group inherits does not switch the check off.
- A rule finer than a permission, such as one that reads the route's namespace, belongs to the host's own authorization on the mapped group through `ConfigureEndpoints`, where each endpoint's `ActaOperationAttribute` names its operation and permission.

Where a caller's token carries scopes, one line defines the four policies in place of the four above:

```csharp
builder.Services.AddAuthorization(options => options.AddActaScopePolicies());
```

- A scope is a permission's name: `acta.read` holds read on every ledger the host answers for.
  With a ledger's name in the middle it holds on that ledger alone: `acta.eu.read` is read on `eu`.
  A scope names a ledger as the ledger is named, so `acta.EU.read` is not a scope for `eu`.
- `acta.admin` covers control, enqueue and read, and `acta.control` and `acta.enqueue` each cover read.
- The ledger a request asks about is the one its `X-Acta-Ledger` header names, and the host's own where it sends none.
  A ledger with no name is held by `acta.read` and the like alone.
- On a host whose ledger has a name, a caller with a scope for any ledger opens the dashboard's pages, `GET /ledgers` and `GET /capabilities` with no header: a caller who may read `us` alone still has to find it.
  `GET /ledgers` then lists only the ledgers the caller may read, and `permissions` in the host's capabilities are those on the host's own ledger.
  Acta's own check makes this admission; a `RequireAuthorization` of the host's that asks one of these policies runs before it and is about the host's own ledger.
- Scopes are read from the `scope`, `scp` and `roles` claims of an authenticated identity, under the name the token gives each or the one ASP.NET Core maps it to, split on spaces; Microsoft Entra puts an application's permissions in `roles`.
  A role of the host's own that is spelled like one of these scopes counts as one, and anything else counts for nothing.
- Both ends check: the host a request arrives at, and the ledger it is sent on to.
  Each needs `RequirePermissions` and has to accept the caller's token, its issuer and audience; both then read the same scopes from it.
- A host that writes its own four policies, as for roles of its own, gets the request as the policy's resource and reads the header from it.
  `GET /ledgers` asks the read policy once for each ledger, with that ledger's name in the header, and leaves out the ones it refuses; so that a caller reaches the list at all, such a policy admits a request with no header to `acta.read` for any caller who holds something on some ledger.

## Retention

Acta keeps finished work and its history for 90 days; change it in one place, and a job that should go sooner or stay longer says so.
A job landing terminal gets `retention_until_utc` from its definition: the `Retention` its `[Job]` states, or `JobsOptions.Retention` where it states none, which the deploy writes to the definition, so applications that deploy one namespace set the same `JobsOptions.Retention`.
`Retention = "never"` is stored as 2,147,483,647 seconds, the largest value the column holds, about 68 years: a definition states that number over HTTP and in `definitions_view`, the dashboard shows it as "never", and its jobs' `retention_until_utc` falls 68 years after they finish, while their events and alerts still go once `JobsOptions.Retention` has passed.
The hourly `sys.retention` job deletes terminal jobs past it, with their checkpoints, steps, and settled alerts, and deletes events and alerts once `JobsOptions.Retention` has passed, 90 days by default, and stopped or dead workers once it has passed since their last heartbeat and their last event, so every event keeps its worker.
One event stays past `JobsOptions.Retention`: the event of the timed-out wait that ended a job, for as long as the job stays as it ended, because a restart reads in it which wait to open again.
That event can outlive the worker it names.
The job sweep finds its own namespace's expired jobs through an index on `retention_until_utc`, oldest first, so it reads the expired jobs and none whose date has not come, however the namespace's retentions are mixed.
A job keeps the date it landed with: a `Retention` you change, a job's or `JobsOptions.Retention`, applies to jobs that finish after the deploy that writes it.
A pass deletes a bounded number of rows of each kind; one that reaches that with rows still expiring, or that deleted jobs and has more of its walk left, runs again at once instead of waiting for the next hour, so a busy namespace is swept back to back until it has caught up.
The expired jobs a rule below keeps, such as the finished children of a parent that has not finished, stay in the walk's path, and the sweep keeps its place between passes so it moves on past them.

While its definition is live, retention keeps a permanent job that a schedule names whatever its status, a cancelled or failed one too, since the next deploy would register its declaration as a new job and undo the stop.
A retire leaves an `Idle` permanent job `Idle`, and retention deletes only finished jobs, so a retired definition's permanent job goes once it is cancelled or has failed: then, like any finished job, at its `retention_until_utc` and under the rules below.
Like every job it holds at most one result: its latest successful firing's, cleared when the next firing is claimed.
`sys.retention` also purges `Orphaned` declared schedules and any schedules (declared or dynamic) belonging to a `Retired` definition once `JobsOptions.Retention` has passed since their last modification, recording `schedule.removed` for each purged schedule; a schedule that names a permanent job stays as long as that job does; re-registering a retired definition before the retention window elapses revives and retimes its dynamic schedules.

A job in a tree is kept until its direct parent and every non-permanent ancestor above it (its lineage root included) have finished and are due themselves, so a tree goes from the leaves up once those ancestors are due, and a job restarted before then finds its children in place.
An ancestor in another namespace counts the same way.
A permanent root holds only its own direct children: deeper descendants go once every non-permanent ancestor above them has finished and is due, while the children of an `Idle` permanent job stay, and a stopped one's go at its `retention_until_utc` though the job itself stays while its definition is live.

A job is kept past its retention while one of its alerts is undelivered, since the failure it reports has reached nobody yet; its settled alerts are deleted with it, an open incident included, so no alert outlives its job and its reminders end there.

Jobs, events and workers also wait for the alert projector.
Retention judges a namespace's finished jobs and its events at the earlier of their cutoff and the instant its `sys.alerts` has read to, one instant for the whole namespace: a job goes once the projector has read past its `retention_until_utc`, an event once the projector has read past it, and a stopped or dead worker once the projector has read past its last heartbeat and its last event.
A paused or cancelled `sys.alerts`, or one held at an event it skipped as poison, therefore holds back every job, event and worker of its namespace from that instant on, by design, while alerts, locks, and lanes are swept as usual.
Resume it, or fix the definition whose event it skipped or turn that definition's alerts off, rather than work around it; the next passes catch up ([known limitations](./known-limitations.md#execution-model)).

`JobsOptions.Retention` is a hard cap on alerts: an alert past it is deleted even if it was never delivered or is still open, and a pass that deleted undelivered alerts logs one warning (`reason=alert-retention-cap`).
If that line appears, find out why delivery is not settling.

Retention removes Acta's record of finished work and nothing else, such as your business data or backups.
No verb deletes a job sooner: to stop work, cancel it, and a parent's cancel takes its whole non-terminal subtree, which retention then deletes from the leaves up once it is due.
To control a backlog, pause, cancel, reschedule, or add capacity.

## What maintenance does for you

Workers heartbeat their leases (`HeartbeatInterval`), and once a lease one worker's heartbeat takes the namespace's recovery pass, which reclaims jobs whose lease lapsed (back to Ready in budget, terminal Failed past `MaxAttempts`, with retention stamped), marks silent workers Dead after `WorkerDeadAfter`, and re-raises any child-completion latch a crash left pending; `sys.retention` runs the purge.
A lost attempt is therefore reclaimed on the first pass after its lease lapses: one to two leases after its worker's last heartbeat, plus up to a heartbeat for the pass (180 to about 400 seconds at the default heartbeat; [Heartbeat and recovery time](#heartbeat-and-recovery-time) has the figures for others), at the latest on the pass that marks the worker Dead.
The namespace's row keeps the pass's due time, so a restarted host keeps the cadence instead of running a pass at its start.
SQLite is the exception: a starting worker releases the work of ended processes on the same machine and runs a pass at once.
If a job looks stuck in `Executing`, check the worker's `last_seen_at_utc` first; recovery is automatic once the lease lapses.

## Production guide

Production-facing checklist for running Acta safely.
The data model, the schema and the persisted codes, is frozen at 1.0, and schema changes ship only as additive migrations ([freeze policy](./compatibility-and-support.md#freeze-policy)), so this is the guidance for production deployments, not for an evaluation.

### Production checklist

- Choose SQL Server or PostgreSQL for distributed multi-worker deployments.
  Use SQLite for embedded single-node deployments, local development, demos, and tests.
- Apply Acta migrations and deploy the app's jobs in a deployment step before workers start, with `<app> jobs migrate` ([Migration ownership](#migration-ownership), [Deploying jobs](#deploying-jobs)).
  The host calls `j.AddCli()` for it ([Built-in control CLI](#built-in-control-cli)).
  Whether `MigrateOnStartup` is on depends on whether the application's login may run DDL and on how your organisation applies migrations: keep it `false` where a deploy step or a DBA applies them, and an application that owns its database and migrates it at its own start, such as a service with a SQLite file of its own, may set it.
  A start under it records no version, so in a namespace no `jobs migrate` or `jobs deploy` has deployed every start writes its own build's definitions, and with builds that overlap an older one that restarts writes its definitions back.
  A worker start writes no definition or schedule, and refuses to start in a namespace its build has not deployed in.
- Run one Acta package version across the workers of a namespace, apart from the overlap of a rolling deploy.
- Deploy with a rolling restart: run `<app> jobs migrate`, start the new build, stop the old one.
  See [Rolling deploys](#rolling-deploys) for what each build does with the other's jobs.
- Set `JobsOptions.DeploymentVersion` (in `ConfigureOptions`) to a build id or git SHA, or let it default to the entry assembly's informational version.
  Builds must differ in it to be told apart: an app that is `1.0.0` on every build is one version to Acta.
- Keep `Advanced.HeartbeatInterval` identical across replicas of a namespace; the lease and dead-worker windows derive from it.
- Leave `MaxConcurrentExecutors` unset unless [Worker count and executor count](#worker-count-and-executor-count) names your case: a worker left unset runs sixteen executors per processor, from 32 to 256.
  The most handlers a namespace runs at once is `processes * workers per process * MaxConcurrentExecutors` (one worker per `AddWorker(...)`); hold a downstream system's limit with the job's `ConcurrencyLimit` or `RateLimit`, which count across every worker.
- On CockroachDB and YugabyteDB, set `MaxConcurrentExecutors` from what the cluster sustains.
  A worker left unset follows the host's processors (sixteen executors per processor, from 32 to 256), and every handler write goes through the cluster's consensus, so handlers beyond the cluster's write capacity queue inside the database until their commands time out.
  The fences and retries keep that correct, and it is slow: in one release run, eight workers at 64 executors ran 512 handlers against one YugabyteDB node that sustained about 75 jobs a second, and handler writes ran past the command timeout.
  Start low, and raise it while handler writes stay well inside the timeout.
- Keep inline payloads small.
  Store large or sensitive bodies externally and enqueue references.
- Expose the dashboard/API remotely only behind host authentication and authorization.
- Enable HTTP controls only for authorized operators.
- Configure alert channels and decide whether missing alert channels should warn or fail startup.
- Review retention windows for jobs, events, alerts, and terminal (stopped or dead) workers.
- Review [retention](#retention), including backup retention.
- Verify backup and restore behavior with queued, executing, and terminal jobs.
- Drill the [documented failure modes](#what-happens-if) for worker loss, SQL outage, and restore.
- Test a rolling deploy with mixed old and new workers and queued rows before relying on one.
- Review known limitations before using Acta in production: [`known-limitations.md`](./known-limitations.md).

### Provider choice

Use SQL Server or PostgreSQL when more than one process will claim work from the same namespace.
They are the server providers and the right default for service deployments.
A PostgreSQL database must keep a deterministic collation, which is the default, so that keys compare exactly.

`Acta.Postgres` (`UsePostgres`) also runs on **CockroachDB** and **YugabyteDB** with automatic server detection and no separate registration.
Both are tested locally with the PostgreSQL conformance suite on one node and with 3-node cluster member-stop failover and cross-node stamp checks per release, while CI, release chaos validation, and the published benchmark stay on PostgreSQL, SQL Server, and SQLite ([compatibility and support](./compatibility-and-support.md)):

- **CockroachDB** requires `READ COMMITTED` (`default_transaction_isolation = 'read committed'`, with cluster setting `sql.txn.read_committed_isolation.enabled = true`, which defaults to `true`).
  Set `Options=-c default_transaction_isolation=read\ committed` in the Acta connection string, or set the database or role default (`ALTER DATABASE <db> SET default_transaction_isolation = 'read committed'` or `ALTER ROLE <role> SET default_transaction_isolation = 'read committed'`).
  Acta checks effective `transaction_isolation` once per session on first CockroachDB open and during migration and startup preflight, refusing `SERIALIZABLE` with an error naming the session's isolation level and how to enable `READ COMMITTED` because CockroachDB ignores `FOR SHARE` execution fences and refuses laned enqueues under `SERIALIZABLE`.
  An external outbox source on CockroachDB may remain `SERIALIZABLE` because its inline writes open `READ COMMITTED` blocks.
- **YugabyteDB** requires `yb_enable_read_committed_isolation = true` (default in v2025.2+) and `durable_wal_write = true` for durability.
- On a multi-node CockroachDB or YugabyteDB cluster where the connection string lists node hosts, add `Load Balance Hosts=true;Host Recheck Seconds=0` so sessions spread across nodes and reconnect without Npgsql's 10-second host-recheck delay after a node failure.

Use SQLite when the database is embedded in one process.
SQLite is useful for how-tos, local exploration, tests, and small single-process tools.
Several processes can share one SQLite file on one machine, as the demos do, but it is discouraged: they take turns at its one write lock, and an enqueue wakes only its own process.
On SQLite, Acta's tables share `main` with the application's under the schema's prefix (`acta_jobs`), so keep those names free in that file; [known limitations](./known-limitations.md#storage-and-providers) lists what a clash does.

An idle worker learns of a job another process enqueued at its next poll, at most `Advanced.SafetyPollInterval` later (1 second by default); an enqueue in the worker's own process wakes it at once, except one written inside the caller's own transaction, which wakes nobody and is found by the poll.

### Migration ownership

Who applies Acta's migrations follows how your organisation applies its own: a deploy step, a DBA, or application startup where the application's login may run DDL.
Each way applies exactly what the database lacks:

| Where | How |
| --- | --- |
| Application startup, in development or where the application's login may run DDL and your organisation lets it migrate | `MigrateOnStartup = true`: startup creates the database if it is missing, then applies. On PostgreSQL and SQL Server it creates only a name that matches `[a-z][a-z0-9_-]*`, at most 63 characters; a database that exists may have any name. |
| Deploy step | `<app> jobs migrate`, or `{Provider}Migrations.ApplyAsync` from code. A server database must exist; SQLite creates the file. |
| A DBA | The script for your provider: [`schema-pg.sql`](./reference/schema-pg.sql) (PostgreSQL and YugabyteDB), [`schema-cockroach.sql`](./reference/schema-cockroach.sql), [`schema-mssql.sql`](./reference/schema-mssql.sql), [`schema-sqlite.sql`](./reference/schema-sqlite.sql). |

`jobs migrate` runs your app with its own `Use{Provider}` options, so it migrates the connection string and schema the workers use, and then deploys the app's jobs ([Deploying jobs](#deploying-jobs)).
It is a verb of the [built-in control CLI](#built-in-control-cli), so the host calls `j.AddCli()` inside `AddActa(...)`; without that call the same command line starts the workers.
Hand it the deploy login through configuration and run it before the new build starts.
The example assumes the app reads its connection string with `GetConnectionString("acta")`, as the [wiring shape](./developer-guide.md#wiring-shape) does:

```
$ ConnectionStrings__acta="<DDL login>" dotnet MyApp.dll jobs migrate
ledger eu
applied M20261220125055_init to schema acta
namespace billing: 1.6.1+b81d04e (Production)
  added    sys.alerts
  added    sys.retention
  added    send-invoice
  0 jobs unchanged
```

- A second run prints `schema acta is up to date` and each namespace with its jobs unchanged.
  It exits 0, or 1 with the database's error, a deploy refused for [contract drift](#contract-drift), or a configured ledger name the ledger does not answer to ([Ledger identity](#ledger-identity)), after which the schema it applied stays applied; `--json` prints `{"ledger":{...},"schema":"acta","applied":[...],"refused":false,"namespaces":[...]}`, and a refused deploy ends its report with `the deploy was refused, so no definition was written; the schema stays applied`.
  A refusal for the ledger name prints the schema report with no ledger (`"ledger":null` under `--json`) before the error.
- It never creates a PostgreSQL or SQL Server database, never opens `master` or `postgres`, and never touches an outbox table.
- Locally it is `dotnet run -- jobs migrate`; on a container platform, run the same image with the arguments `jobs migrate` as a pre-deploy job ([from a container](#from-a-container)).
- A verb runs while your host starts, and the process exits when it is done.
  A hosted service registered before `AddActa` has started by then and is ended without a stop, and one registered after it never starts, so register Acta before any service that should not run for a verb.
- A separate tool calls `await PostgresMigrations.ApplyAsync(connectionString, schema: "acta")`, or `SqlServerMigrations` or `SqliteMigrations`, which returns the names it applied.
  It applies the schema and deploys no job: `jobs deploy` does that.
- From 1.0.0 a rollback is safe: an older build runs against the newer schema, and its `jobs migrate` changes nothing.
- The provider's schema script re-creates every routine and view on each run, so re-running it is safe; run it with a client that stops at the first error (`psql -v ON_ERROR_STOP=1`, `ysqlsh -v ON_ERROR_STOP=1`, `cockroach sql --set=errexit=true`, `sqlcmd -b`, `sqlite3 -bail`).
  An older release's script stops before it changes a database a newer release upgraded.
  On YugabyteDB, completed DDL survives a failed script and a re-run finishes idempotently.
  On CockroachDB, prefer `jobs migrate` (which unlocks existing `schema_locked` Acta tables beforehand and restores `schema_locked = true` afterward, around one `SERIALIZABLE` transaction with `autocommit_before_ddl = off`); for a manual run of `schema-cockroach.sql`, ensure the session has `autocommit_before_ddl = on` (the default) so re-runs stay idempotent over `schema_locked` tables, expect an auto-commit notice and a harmless `25P01` warning at `COMMIT`, and run only one installer at a time because the auto-commit releases the lock early.
- On SQL Server, every install, the script included, refuses a system database and never changes the settings of a database that already exists.
  Only `MigrateOnStartup`, when it creates the database, turns `READ_COMMITTED_SNAPSHOT` on in it, as EF Core does.
  Acta runs with it on or off; turning it on yourself waits for every other session to leave the database, so do it in a maintenance window.
- On PostgreSQL, SQL Server, and SQLite (and under `jobs migrate` on CockroachDB), a migration runs in one transaction under an exclusive schema lock: on a live system it briefly blocks the statements it collides with, and jobs wait rather than fail.
  On YugabyteDB and manual CockroachDB script runs, DDL commits per statement as noted above.
  On a multi-node YugabyteDB cluster, `jobs migrate` and `PostgresMigrations.ApplyAsync` wait for every reachable host listed in the connection string to observe the new catalog version before returning; if workers connect through a single load-balancer VIP instead of listing each node in `Host=...`, allow one master heartbeat (~1-2 s) after migration before routing traffic to other nodes.
- Every start checks that the database has a history row for each migration the build ships, and fails naming the three ways above if not.
  Rows the build does not know are fine, so an older worker runs against a newer database.
  A hand-edited object is not detected.
- A history row in `migrations` holds the migration's name, when it was applied, and `content_hash`.
  `jobs migrate`, `ApplyAsync` and `MigrateOnStartup` write there the lowercase hex SHA-256 of the migration file as shipped: its UTF-8 bytes with LF line endings, before the schema name is filled in.
  A null `content_hash` means the migration was applied by hand, by the schema script or a DBA's own run.
  Acta only records the hash: nothing compares it, and a null or a value that differs is never refused.

Two logins keep DDL out of the runtime: a deploy login that runs `jobs migrate`, and the workers' login with no DDL right.
On PostgreSQL, set default privileges once, before the first `jobs migrate`, so every table a migration adds is granted as it is created.
Where a DBA creates the schema, grant `USAGE, CREATE` on it in place of `CREATE` on the database; the installer creates the schema only when it is missing:

```sql
GRANT CREATE ON DATABASE "MyApp" TO acta_deploy;
-- in the database
ALTER DEFAULT PRIVILEGES FOR ROLE acta_deploy GRANT USAGE ON SCHEMAS TO acta_app;
ALTER DEFAULT PRIVILEGES FOR ROLE acta_deploy GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO acta_app;
```

The workers' login also uses what PUBLIC holds: PostgreSQL's default EXECUTE on functions, and the schema's own USAGE grants on the job id sequence and on the locks' sequence.
A database that revokes PUBLIC's privileges grants those to the workers' login instead.

On SQL Server, the deploy login needs DDL in the database.
Grant the workers' login on the schema once the first `jobs migrate` has created it; a schema grant covers what later migrations add:

```sql
ALTER ROLE db_ddladmin ADD MEMBER acta_deploy;
GRANT SELECT, INSERT, UPDATE, DELETE, EXECUTE ON SCHEMA::acta TO acta_app;
```

The external outbox's table lives in the producer's database, so Acta never creates it on its own:

- In the producer's own migrations, add `migrationBuilder.Sql(SqlServerMigrations.CreateOutboxScript(schema: "dbo"))` to one EF Core migration, or run the same existence-guarded script through DbUp, Flyway, or a DBA.
- Without a migration tool, call `await SqlServerMigrations.ApplyOutboxAsync(ordersDb, schema: "dbo")` from the deploy step, or at startup in development.
  It creates the table when missing (and repairs missing outbox indexes or SQL Server lock-escalation settings when incomplete), returning `true` when it runs DDL and `false` when complete, while leaving existing rows intact.
- Name the schema whenever the deploy login differs from the relay's: an unqualified table resolves through the login's default schema on SQL Server and `search_path` on PostgreSQL.
- A table or schema other than the default must match `source.Table` and `source.Schema`.
- Give the producer's and the relay's logins SELECT, INSERT, UPDATE, and DELETE on the table; neither needs DDL.

#### From a container

The verb is an argument of the application and not a shell command, so an image without a shell runs it like any other, and one command applies the schema and deploys the jobs.
The image's entry point is in the exec form, which passes the arguments on; `ENTRYPOINT dotnet MyApp.dll` needs a shell and drops them:

```dockerfile
ENTRYPOINT ["dotnet", "MyApp.dll"]
```

```bash
docker run --rm -e ConnectionStrings__acta="<DDL login>" registry.example/myapp:1.6.1 jobs migrate
```

On Kubernetes it is a `Job` that finishes before the deployment rolls out, with the deploy login in a secret of its own:

```yaml
apiVersion: batch/v1
kind: Job
metadata:
  name: myapp-migrate-1-6-1
spec:
  backoffLimit: 0
  template:
    spec:
      restartPolicy: Never
      containers:
        - name: migrate
          image: registry.example/myapp:1.6.1
          args: ["jobs", "migrate"]
          env:
            - name: ConnectionStrings__acta
              valueFrom:
                secretKeyRef: { name: myapp-deploy, key: acta }
```

The pod's exit code is the verb's, so a refused deploy fails the `Job` and the rollout that waits for it.

### Beside EF Core migrations

An application that keeps its own tables with EF Core migrations has two sets of migrations in one database, and each keeps its own history.
EF Core records the application's in its history table, and Acta records its own in the `migrations` table of Acta's schema.
EF Core writes a migration from the context's model, which holds none of Acta's tables, so no migration of yours creates or changes them, and a new Acta release adds nothing to your migrations folder.

Apply Acta's migrations where the application applies its own, as the step after:

| The application's migrations run | Acta's run |
| --- | --- |
| In the deploy pipeline, by `dotnet ef database update` or a migration bundle | As the next pipeline step, by `<app> jobs migrate` |
| In a migrator of your own, by `Database.MigrateAsync()` | After it, by `{Provider}Migrations.ApplyAsync`; then `<app> jobs deploy`, since `ApplyAsync` deploys no job |
| By a DBA, from a script | By the same DBA, from the provider's schema script; then `<app> jobs deploy` |
| At startup in development, by `Database.MigrateAsync()` | At startup, by `MigrateOnStartup = true` |

A migrator that does both, with the deploy login:

```csharp
await using var db = new ShopDb(new DbContextOptionsBuilder<ShopDb>().UseNpgsql(connectionString).Options);
await db.Database.MigrateAsync();
var applied = await PostgresMigrations.ApplyAsync(connectionString, schema: "acta");
```

- Neither set reads the other's tables, so their order matters in one case only: a context registered with `UseActaOutbox()` saves into the outbox table, which a migration of yours creates.
- An upgrade of Acta is the same step again.
  A build refuses to start on a database that lacks a migration it ships, and `jobs migrate` and `ApplyAsync` apply exactly what is missing.
- `Database.EnsureCreated()` creates the application's tables only in a database that has no table at all, so once Acta's are there it creates nothing.
  Use migrations.
- `dotnet ef dbcontext scaffold` reads the database, Acta's tables included: name your own schemas or tables to it.

### Deploying jobs

`<app> jobs deploy` writes the job definitions and schedules of every namespace the host runs a worker for, and records the app's version there.
It applies no migration and needs no DDL right, so the workers' login can run it; `jobs migrate` applies the schema and then runs the same deploy.
Production deployments run those verbs with `j.AddCli()` ([Built-in control CLI](#built-in-control-cli)), or call `await host.MigrateActaAsync()` / `await host.DeployActaAsync()` programmatically from a migration runner without opting into CLI argument handling.

```
$ dotnet MyApp.dll jobs deploy
ledger eu
namespace billing: 1.6.2+5c0ffee (Production)
  added    refund-invoice
  changed  send-invoice
  11 jobs unchanged
  not declared by this build: old-report
```

- The first line names the database the deploy went to: its ledger's name, or `ledger (no name)` for a ledger that has none ([Ledger identity](#ledger-identity)).
  A database's first deploy, a start under `MigrateOnStartup` included, gives it the ledger, so a dry run of that deploy, or a first deploy that is refused, prints none.
- The version is `JobsOptions.DeploymentVersion`, by default the entry assembly's informational version.
  A version's first deploy in a namespace adds a row to `deployments` (read it through `deployments_view`), and the version becomes the namespace's current one, `namespaces.deployment_version`.
- Each definition keeps the version whose deploy introduced it in `definitions.created_deployment_version` (in `definitions_view` and the definition read); no other deploy changes it.
- A version that deployed in the namespace earlier and is not its current one is an older build: its deploy changes nothing in the namespace, says so, and exits 0.
  `--force` deploys it and makes it current, which is how a rollback restores the earlier definitions.
- Every run that deploys leaves a `namespace.deployed` event on the namespace, also a run that changed nothing: its message names the version and the one it replaced, and its details carry `deploymentVersion`, `previousDeploymentVersion`, `forced` (the run was given `--force`), the `added` and `changed` job names, and `nameChanges`, a summary of the durable names it changed cut at 512 characters (`send-invoice: removed step charge-card, added step charge`).
  The summary is a diagnostic that retention removes with the event, not a record of a job's contract.
  An older build's skipped run leaves none.
- A job is `changed` when its policy, its contract, its durable names, or a schedule it declares for this environment differs from what is stored: a new cron, an added or dropped `[Schedule]`, a changed bound.
  The line names the job; a retimed schedule also leaves its own `schedule.retimed` event.
- Every namespace is written in one transaction.
  A failure or a [refusal](#contract-drift) in any leaves all of them as they were, and the verb exits 1; after `jobs migrate`, the schema it applied stays applied.
- The name after the version is `JobsOptions.EnvironmentName`, which decides the schedules a `[Schedule(Environments = ...)]` declares.
  Run the verb with the workers' configuration.
- `not declared by this build` lists the active definitions the build does not carry.
  The deploy leaves them as they are, their stored durable names included.
- `--json` prints `{"ledger":{...},"dryRun":false,"refused":false,"namespaces":[...]}`: `ledger` is `ledgerName`, `displayName` and `description`, or null when there is none, and `namespaces` holds one object per namespace: `namespace`, `deploymentVersion`, `environment`, `currentDeploymentVersion`, `older`, `added`, `changed`, `unchanged`, `undeclared`, `refused`, `payloadChanges` (each a `job` and the `change`, such as `input type A -> B`), `nameChanges` (each a `job`, `kind`, `name`, and `change` of `added`, `removed`, or `guard`, and a `guard` change also its `storedGuard` and `buildGuard`, `none` for a step without one), and `unknown` (each a `job` and the `kinds` it could not check).
- A script that parses `--json` sends the app's console log to stderr: the JSON goes to stdout, and so does the default console logger, with any warning the run logs.
  Set `Logging__Console__LogToStandardErrorThreshold=Trace` in the step's environment.
- A schedule that names a calendar needs that calendar published first: the deploy fails on a family with no published version ([Calendars](./scheduling.md#calendars)).
- A host that runs no worker deploys the ledger alone: its `jobs deploy`, its `jobs migrate` and its start under `MigrateOnStartup` add the database's ledger row when it has none, name an unnamed ledger with the configured name, and write no namespace.

A worker start writes none of this.
It reads its namespace and refuses to start, naming `jobs deploy`, when:

- nothing has been deployed in the namespace;
- the namespace has deployed versions and the worker's own is not one of them, which is what stops a local build pointed at production;
- the build declares a job with no definition there, which means the deploy ran with other options than the workers (`Advanced.RunSystemJobs`, the outbox relay), or another build deployed under the same version.

Development needs no deploy step: with `MigrateOnStartup = true`, startup applies the schema and then writes the definitions and schedules before the workers start.
It records no version, so the namespace stays open to any build, and it writes nothing in a namespace a deploy verb has deployed.
That holds on a developer's machine too: after one `jobs migrate` or `jobs deploy` against a local database, startup no longer writes there, so keep using the verbs or delete the database.
`jobs debug` runs a stored job from any build and writes no definition.

Running `jobs deploy`, or `jobs migrate` under the deploy login, as a step before every pod starts is safe: an older pod's run changes nothing in its namespaces.

#### Ledger identity

A ledger is one Acta database.
Its identity is its name, held in the one row of the database's `ledgers` table beside a display name and a description, which a deploy writes when its host configures them and an operator may set by hand ([Describe The Ledger](#describe-the-ledger)).
The table refuses a second row, since its key, `ledger_id`, is always 1.
`jobs.Ledger.GetAsync()` reads it.
A host holds the copy it loaded or its own deploy committed, which `jobs.Ledger.Current` and the `ledger` of `GET /capabilities` answer without a read, null while it holds none.

- The database's first committed deploy adds the row: `jobs deploy`, `jobs migrate`, or a start under `MigrateOnStartup`, from a host that runs a worker or from one that runs none.
  A dry run and a refused deploy add none, and the schema script and `{Provider}Migrations.ApplyAsync`, which deploy nothing, leave the table empty, so a database provisioned from a migrated copy has no ledger until its own first deploy.
- A name is optional: up to 16 lowercase letters, digits and inner hyphens, starting with a letter, such as `eu` or `eu-west-1`.
  There is no default name and no reserved one, and a ledger with no name prints every ref bare.
- A host configured with a ledger name names an unnamed ledger with it at its deploy, a start under `MigrateOnStartup` included.
  A ledger keeps the first name it is given: the name is its whole identity, every address it hands out carries it, and a rename is not supported.
  The deploy that names it logs one warning, with the name in the `ActaLedger` field: `Acta ledger is now named (eu). The name is permanent: every ref this ledger hands out carries it, and a host configured with another name is refused.` When the ledger has a name and the configured one is another, the host's deploys and starts are refused, and so is every CLI verb that reads the database: `This host is configured for ledger 'eu', and its database is ledger 'us'.` The verbs exit 1 with the message on stderr, under `--dry-run`, `--force` and `--json` too, and `jobs deploy` then prints nothing on stdout.
  `jobs migrate` and a start under `MigrateOnStartup` apply their migrations before the refusal, and the migrations stay applied ([Migration ownership](#migration-ownership)).
  An empty or whitespace configured name is refused, not read as unset.
  With no name configured nothing is checked.
- A host configured with `DisplayName` or `Description` writes each at its deploy, a start under `MigrateOnStartup` included, over what the row has, and a host that configures neither leaves both.
  Each is trimmed and runs to 128 and 512 characters.
  Hosts of one ledger configure the same values: two that differ write over each other at every deploy, an older build's run included.
  No event and no log line records the write.
- On a named ledger every ref Acta hands out is an address, the ref, `@` and the name (`job_...@eu`): in results, HTTP bodies and `Location` headers, CLI output, the `ActaJobRef` and `ActaAlertRef` log fields, alert notifications, and an event's `subject`.
  Acta prints the name also for a ref it was given bare.
  Every ref Acta stores stays bare, so naming a ledger changes no row but its own.
- Before naming a ledger whose jobs are in flight, check that the application builds no lock key or idempotency key from a ref's text ([durable names and keys](./developer-guide.md#renaming-a-step-variable-signal-or-timer)): a job replays under the keys its ref prints.

#### Contract drift

A deploy is contract-aware: it compares each stored job with the build's declaration of it, and reports the drift under the job's `changed` line.

```
$ dotnet MyApp.dll jobs deploy
ledger eu
namespace billing: 2.4.0+0ddba11 (Production)
  changed  send-invoice
    removed  step charge-card
    added    step charge
    unknown  variable: not every name was read, so compatibility is not established
  12 jobs unchanged
  refused: contract drift under ContractDriftMode Fail
the deploy was refused, so nothing was written
use --force to deploy it
```

- `payload` names a changed input or result type or payload format: enqueues from then on use the new contract.
- `removed` and `added` name the step, signal, timer, variable, and child names the handler records ([durable names are a contract](./developer-guide.md#what-a-deploy-checks)).
  A rename is a removal and an addition, and a job in flight that recorded the old name finds nothing under the new one: a renamed step runs its effect again.
  `guard` names a step whose guard changed, with the stored guard and the build's, such as `none -> at-most-once`.
  `weakened` names a step that lost its at-most-once guard.
- `unknown` names a kind the build, or the build that deployed before it, could not read in full.
  The deploy cannot establish compatibility there, and refuses nothing it cannot prove: a removal counts only where the build read the kind in full, and a guard that could not be read, shown as `unknown`, decides nothing.
- `JobsOptions.ContractDriftMode` decides the rest.
  Under `Warn`, the default, the deploy goes on and logs a warning for each changed payload contract, each job with a removed name, and each job with a step that lost its guard, once, after it commits.
  Under `Fail` a changed payload contract, a proven removal, or a lost guard refuses the deploy: it writes nothing in any namespace, prints the report, and exits 1.
- `--force` deploys the drift `Fail` refuses, for that run only, on `deploy` and on `migrate`, as it deploys an older build.
  A rollback under `Fail` is drift too, since the older build removes the names and drops the guards the newer one added, so the older build's `jobs deploy --force` alone deploys it.
- A start that deploys under `MigrateOnStartup` with `Fail` throws `ContractDriftException` on the same drift and writes nothing.
  A worker start does not compare.
- Acta's own `sys.` jobs are not compared.
  The names a definition last deployed with are its `manifest` column, also in `definitions_view`.

#### Dry run

`jobs deploy --dry-run` is the real deploy rolled back, so its report is the one the deploy would print, refusal included, except the ledger line, which shows the ledger as the database had it.
It makes no committed change to Acta's stored state, logs no drift warning, and exits as the deploy would: 0, or 1 when the deploy would be refused.
It ends with `dry run: nothing was written`, or with `dry run: nothing was written; the deploy would be refused` and the `--force` line when the deploy would be refused.

- It is not a read verb: it needs the deploy's rights, takes every namespace's schedule lock for as long as a deploy holds it (admissions and settlements wait), may use up identity values, and logs as a deploy does.
- `--dry-run --force` shows what `--force` would deploy.
- `jobs migrate` refuses `--dry-run` with exit 64: the schema it applies first cannot be rolled back.
- In a pipeline, run `jobs deploy --dry-run` as the check before the release step: a nonzero exit stops it, and `--json` gives the step `refused` and each namespace's `payloadChanges`, `nameChanges` and `unknown` to read.
  Then run `jobs deploy`, or `jobs deploy --force` once someone has accepted the drift.

### Rolling deploys

Deploy: run `<app> jobs migrate`, start the new workers, stop the old ones once the new ones are healthy.
On SQLite, where one process uses the file, there is no overlap: stop the old build, run the new build's deploy verb, then start it.
Rollback: start the old build, stop the new one; its version has deployed, so its workers start.
To put the old build's definitions and schedules back as well, run its `jobs deploy --force`.
A rollback runs the older handler on rows the newer build wrote, so a member the older input type lacks is dropped when it reads the row, with no error; where that loses meaning, put the new member behind a new job name.
While both builds run:

- Either build may claim a job only the other can run.
  The worker without the handler hands it back to `Ready` without charging a failure and stops claiming that definition.
- A deploy never retires a definition, so the old fleet finishes its jobs and a rollback finds nothing missing.
- Definitions and schedules are the current deployment's, and an older build cannot overwrite them: its workers write nothing, and its deploy changes nothing unless forced.
  Where an older build's own declaration of a job differs, its worker runs the job under the deployed values of the policy an operator can override (priority, attempts, limits and the rate meter they spend from, timeouts, retention, alert routing); the rest is that build's own.
- A schedule the new build dropped is orphaned (`schedule.orphaned`), and comes back, without its pause, when a build that declares it deploys (`schedule.retimed`).
  Pause the job, not the schedule, to hold it across a rollback.
- A schedule that holds a status, expression kind, misfire strategy, full behavior, or expire action the older build does not know is not that build's to admit: its workers leave the row alone and admit every other schedule.
  After a rollback no worker admits it, and it shows as overdue; the older build's `jobs deploy --force` puts its own declaration back, and `resume` clears a status it cannot read.
- Under `ContractDriftMode.Fail` a deploy is refused while a stored payload contract differs from the build's own, the build removes a durable name, or a step loses its at-most-once guard ([Contract drift](#contract-drift)), and `--force` deploys it, a rollback included.
  A worker start does not check it.
- A step's at-most-once guard is the running build's own argument, and the deploy check sees only what is deployed.
  While workers of a build without the guard still run, or after a rollback to them, a step the guarded build started and never recorded can run again.
- Migrations are forward-only and additive, and an older build never rewrites what a newer one migrated.

Jobs of a definition only the withdrawn build carried stay `Ready` until a build with the handler returns or an operator retires the definition (`IJobs.Definitions.RetireAsync`, `POST /definitions/{namespace}/{name}/retire`, or the dashboard).
Retiring cancels the definition's parked jobs with `definition-retired`, lets running attempts finish, and rejects new enqueues.
A retired definition stays retired while workers that still carry it start; the next deploy by a build that declares it reactivates it.
Until then, a long run of such jobs slows the claims of every worker that lacks the handler.

### Coexisting with your application's packages

Acta declares only minimum versions for its database drivers (`Npgsql`, `Microsoft.Data.SqlClient`, `Microsoft.Data.Sqlite`): floors, never upper bounds ([how a floor is set](./compatibility-and-support.md#dependency-minimums)).
Your application stays free to pin the driver version it needs, including through Central Package Management; NuGet resolves one driver for the process and Acta uses whatever it resolves.

An upper bound in package metadata would not actually protect you: NuGet demotes a version-range conflict to a warning that most builds never read.
So the check runs at startup instead: the provider compares the major version of the driver actually loaded against the majors Acta was tested with, and logs one warning naming the loaded major and the tested ones when it is not among them.
The host keeps running, because a driver often moves when another library pulls in its next major; the warning tells an operator which version is running untested, and the conformance suite is what clears a new one.

Acta's own packages are one version in a process.
A provider package (`Acta.Postgres`, `Acta.SqlServer`, `Acta.Sqlite`) holds the SQL the engine runs and calls into it, so the two work only as the pair released together, and a provider depends on its `Acta` version or a newer one, which lets a project that bumps one package mix them.
A host therefore refuses to start when a provider it selects, for its ledger, a peer ledger or an outbox source, is of another version than `Acta`, with an exception that names both: upgrade every Acta package in one step.

### Worker count and executor count

Each `AddWorker<TManifest>()` starts one worker in a process, and that worker owns exactly one namespace; a process can run several.
You can run several replicas of the same namespace for horizontal capacity; every worker is a peer and claims work competitively from SQL.

Keep a namespace at 8 workers or fewer.
Its workers all claim from one head of the claim index, which leads with the namespace, so past that each worker added makes claims queue on the head and completions wait on claims: on PostgreSQL and on SQL Server a single namespace drained no faster with 16 workers than with 8.
Size a namespace by its work (peak jobs per second times average handler seconds, divided by executors per worker) plus a spare for a crash or a deploy, and when it needs more than 8 workers, split its work across a second namespace, which has a claim head of its own.

A worker that falls behind on writing its completions writes them on two calls.
A worker writes what its handlers finished batch after batch, each in one database call, so its completions run on one session of the server.
When it takes a full batch to write and another full batch already waits, it writes the waiting one on a second call, and it is back to one call when less than a full batch waits.
The second call takes one more connection from the pool while it runs.
A worker held to fewer than 64 executors never has two full batches waiting at once, so it stays on one call.

Leave `MaxConcurrentExecutors` unset.
A worker runs that many handlers at once, from its first job: sixteen per processor, from 32 to 256.
An executor is held from the claim until its handler's completion is handed on to be written, and a claim takes a job only for a free executor, so while every executor is busy the other due jobs wait Ready in the database.
On SQLite one claim takes at most 64 jobs, because a larger claim costs more a job there, and a worker with more free executors claims again at once.

The count is per worker, and every `AddWorker(...)` in a process is its own worker: two workers in a process each run their own count, and six replicas of a namespace run up to six times one worker's count before job-level limits apply.

Set a number only in these cases:

- **One job at a time**: `MaxConcurrentExecutors = 1` on the namespace's only worker is the developer guide's [best-effort serial dispatch](./developer-guide.md#ordering-and-exclusion).
- **CockroachDB and YugabyteDB**: set `MaxConcurrentExecutors` from what the cluster sustains ([Production checklist](#production-checklist)).
- **Handlers that compute rather than wait**: more executors than processors finish no more of them, so set a number near the processor count.
- **Handlers that wait long on outside calls**: each holds its executor for as long as its call takes, so raise the number, up to 1024, where more of them should wait at once.

A downstream system's limit belongs on the job: `[Job(ConcurrencyLimit = N)]` and `RateLimit` count across every worker of the namespace, where a worker's number multiplies with each replica.
The connection pool bounds a worker too: handlers that ask for more connections at once than the pool holds wait their turn for one, so raise the pool's maximum where a worker's database work should run wider than that.
A [step that uses the database](./developer-guide.md#using-the-database-in-a-step) keeps one connection from its first database ask until the transaction ends.
Count one for each executor that should be in that part of the body at once.
On PostgreSQL and SQL Server a step past that count awaits a connection at that line without holding a thread.

Watch database CPU, lock waits, connection pool pressure, job latency, failure rate, and downstream saturation.

### Database server settings

Acta runs on PostgreSQL and SQL Server defaults (for CockroachDB's required `READ COMMITTED` setting and YugabyteDB's `yb_enable_read_committed_isolation` and `durable_wal_write`, see [Provider choice](#provider-choice)).
Under sustained load these settings help, and Acta's bootstrap leaves them to you because each one applies to the whole database or server.

PostgreSQL:

- Raise `max_wal_size` (for example to `8GB`) and `checkpoint_timeout` (to `15min`), and set `wal_compression = lz4`.
  At the 1 GB default a busy queue checkpoints every few seconds, and every checkpoint makes the next change to each page write a full page image to the WAL.
  All three reload without a restart.
- Keep transactions and queries short across the whole database, not only Acta's.
  PostgreSQL removes a dead row only once no transaction and no running query in the database can still see it, and each job a claim takes and each job that completes leaves one in `jobs_state`.
  A report that runs for two minutes keeps every row that dies in those two minutes, and while reports overlap there is no moment without such rows: vacuum stays that far behind.
  A standby that sends `hot_standby_feedback`, a replication slot with an `xmin`, and a prepared transaction nobody finished hold them the same way.
  A claim that starts at its watermark starts past the dead index entries earlier claims left.
  The claim a busy worker makes from the head of the index, about once a second, walks them all, and the tables and their indexes grow until the holder ends ([claim watermark](./sql-internals.md#claim-watermark)).
  Run long reports on a standby that does not send `hot_standby_feedback`, where they hold nothing on the primary.
  On the reporting roles, `idle_in_transaction_session_timeout` ends a transaction someone left open, and `statement_timeout` bounds how long one report holds them.
  [PostgreSQL vacuum health](#postgresql-vacuum-health) has the queries that show what is held and what can hold it.
- Acta sets storage parameters on its busiest tables when a migration applies, on PostgreSQL alone: `autovacuum_vacuum_scale_factor = 0.02` and `autovacuum_vacuum_cost_limit = 2000` on `jobs_state`, `steps`, `checkpoints`, `lanes`, `locks`, `schedules_state` and `workers`, and `fillfactor = 80` on each of those but `jobs_state`.
  It sets a parameter only on a table that carries none of that name, so a value a DBA chose stays.
  Autovacuum takes a table once its dead rows pass `autovacuum_vacuum_threshold` plus that factor of its rows, which on a `jobs_state` of a hundred million retained jobs is about two million dead rows.
  Where that is too late, shorten the retention of the jobs that come in volume (`[Job("import-files", Retention = "1d")]`), or set a lower factor on the table.
- Prepared statements are a setting of the connection string, not of the server.
  Acta sends the same statements again and again, so by default it enables Npgsql auto-prepare with `Max Auto Prepare=64` when the connection string leaves `Max Auto Prepare` unset.
  Override the limit or disable it explicitly with `Max Auto Prepare=0` behind PgBouncer in transaction mode unless PgBouncer is 1.21 or later with `max_prepared_statements` set.
- Acta also sets `No Reset On Close=true` when the connection string leaves it unset.
  Acta leaves no session state on its connections, so the reset Npgsql would send before each reuse of a pooled connection only costs time.
  Keep it on YugabyteDB, where that reset can fail while the command behind it still commits.
- Acta waits 30 seconds for a connection when the connection string leaves `Timeout` unset, where Npgsql waits 15.
  The wait covers a new connection and a free one in a pool whose connections are all in use.

SQL Server:

- Acta waits 30 seconds for a connection when the connection string leaves `Connect Timeout` unset, where SqlClient waits 15.
  SqlClient pools by the exact text of the string, so Acta and an application that share such a string hold a pool each; set `Connect Timeout` in it and they share one.
- Put the transaction log on the fastest storage you have.
  Every claim, every completion batch, and every enqueue commits, so a busy server waits on log flushes (`WRITELOG`) before anything else.
- Consider `ALTER DATABASE ... SET AUTO_UPDATE_STATISTICS_ASYNC ON`.
  Acta's tables grow quickly, and a synchronous statistics refresh makes the query that triggered it wait (`WAIT_ON_SYNC_STATISTICS_REFRESH`); the asynchronous refresh lets it run on the old statistics.
- `jobs`, `jobs_state`, and `lanes` take row locks only (`ALLOW_PAGE_LOCKS = OFF`), so index maintenance rebuilds their indexes: `ALTER INDEX ... REORGANIZE` refuses them, and `REBUILD` works.

### Database clock and lease safety

Acta uses database time for durable scheduling, leases, retention, and event timestamps.
Worker startup checks host/database clock skew and fails loudly when skew is excessive unless `Advanced.AllowClockSkew = true`.

Keep clocks healthy rather than suppressing the check.
A skewed host or database can make leases look expired too early or too late.

The coordination triple is one setting.
Keep `Advanced.HeartbeatInterval` the same across every worker in a namespace; `Advanced.LeaseTtl` (x4) and `Advanced.WorkerDeadAfter` (x7) derive from it and are read-only, so replicas that agree on the heartbeat agree on all three by construction.

The default shape is a 45-second heartbeat, a 180-second lease, and a 315-second dead-worker threshold.
Long-running handlers stay alive through heartbeat extension, which is why no lease window needs inflating to accommodate them.

### Heartbeat and recovery time

`Advanced.HeartbeatInterval` decides how soon a crashed worker's jobs run again, and how long a running attempt outlasts a database that does not answer.
A shorter heartbeat shortens both:

| Heartbeat | Lease | A lost attempt is runnable again after | A running attempt is cancelled after | A silent worker is marked Dead after |
| --- | --- | --- | --- | --- |
| 5 s | 20 s | 20 to 45 s | 12.5 s | 35 s |
| 15 s | 60 s | 60 to 135 s | 37.5 s | 105 s |
| 45 s, the default | 180 s | 180 to 405 s | 112.5 s | 315 s |
| 2 min | 8 min | 8 to 18 min | 5 min | 14 min |

- **A lost attempt is runnable again** four to nine heartbeats after its worker's last one: the lease lapses after four, and the recovery pass that reclaims it runs once a lease, on a worker's heartbeat ([What maintenance does for you](#what-maintenance-does-for-you)).
- **A running attempt is cancelled** by its own worker two and a half heartbeats after the last renewal the database answered: the worker cancels the attempt's token, which a handler that passes it on obeys, and the attempt counts as a failed one ([…the database is unavailable?](#the-database-is-unavailable)).
  An outage longer than the figure costs every running job an attempt, and a shorter one can, because that last renewal may be a heartbeat old when the outage starts.
  A failover of your database should fit well inside it.
- **A silent worker is marked Dead** by the first recovery pass that runs seven heartbeats or more after its last one.

On SQLite a starting worker releases the work of ended processes on the same machine at once, whatever the heartbeat.

A shorter heartbeat is also more database work.
Each worker makes one call a heartbeat, which updates its own row, each lock it holds, and the row of each job it is running, and one worker of the namespace runs the recovery pass once a lease.
A third of the interval is three times those writes.

The interval is also how long a running handler can take to hear of a `cancel`, and a worker to take up a changed override or a retired job.

Leave the default unless a crashed worker's jobs must run again sooner than about seven minutes.
Then take the longest heartbeat that meets the need, hold its cancellation figure against a failover of your database, and set it the same on every worker of the namespace.

### Payload size guidance

Inline payloads are for durable instructions and small results, not file storage.
The default `Advanced.MaxInlinePayloadBytes` is 1 MiB.
It is the hard cap for caller-controlled inline writes such as enqueue inputs, variables, progress, and signal values.

A handler's or a step's result is measured after its body has run, so one past the cap is stored, and the worker logs a warning that names the job, and the step where there is one: `A result of job (...) is past Advanced.MaxInlinePayloadBytes`.
Treat that line as the signal to move the body out of the job.
The result ceiling is 16 MiB, or the cap where you set it higher.
A handler result past the ceiling fails the job for good with `non-retryable-exception`, since a retry would run the handler again.
A step result past it fails the step: uncaught, the job fails for good with `non-retryable-exception`, since its body has run too and a retry would run it again.
A restart runs an ordinary step again and finds an at-most-once one interrupted.

For large files, exports, media, archives, reports, ML inputs, or sensitive data, store the body in file/blob/object storage and enqueue a small reference that includes enough information to verify what the handler reads, such as URI, checksum, byte length, and content type.

Avoid putting secrets and high-volume PII in job inputs, results, tags, or alert text.
Acta state is operator-visible SQL state.

### Dashboard exposure and auth

The rules are in [HTTP API and dashboard](#http-api-and-dashboard), and [`414-dashboard-sign-in`](../learn/400-observability-and-alerts/414-dashboard-sign-in/) is a runnable host with a cookie sign-in and three roles.
A typical remote setup, with controls for one role:

```csharp
builder.Services.AddAuthorization(options =>
    options.AddPolicy("ActaOperators", policy => policy.RequireAuthenticatedUser().RequireRole("ActaOperator")));

app.MapActa("/acta", options =>
{
    options.LocalOnly = false;
    options.EnableControls = true;
    options.ConfigureEndpoints = group => group.RequireAuthorization("ActaOperators");
});
```

Behind a reverse proxy on the same host, `LocalOnly` protects nothing: the peer it checks is the proxy, over TCP or a Unix socket, and the host name it checks is whatever the proxy sends.
Gate remote access with host authorization, and configure `ForwardedHeaders` if the host needs the client's IP.
Keep secrets and personal data out of payloads, since every reader sees them.

With `LocalOnly = false` the control confirmation is no defense against DNS rebinding, since a page that rebinds its own name to the server is same-origin and may send any header; host filtering is, so set `AllowedHosts` to the names the server answers to.

### Alert channel setup

Every worker namespace has an implicit `default` log alert channel.
Add real channels in worker startup configuration:

```csharp
j.AddWorker<BillingJobs>(w =>
{
    w.OwnerTeam = "payments";
    w.AddAlertChannel(
        "ops-oncall",
        AlertTransportKinds.SlackWebhook,
        builder.Configuration["Alerts:SlackWebhookUrl"]!);
});
```

Route a job with `[Job(AlertProfile = ..., AlertChannelName = "...")]`.
`AlertProfile` decides what events project alerts; `AlertChannelName` selects the configured channel.
Keep endpoints and secrets in configuration or a secret store, not in Acta SQL.

Use `AlertChannelValidationMode.Fail` in environments where a missing channel should block worker startup.

### Logs

- Acta logs failures, misconfigurations and rare events, never a line per successful job.
  At Debug it logs the stack trace of the exception a retried attempt threw.
- Every field Acta adds to a line starts with `Acta`, so none clashes with your own fields.
  Every line of an attempt, your handler's included, carries `ActaJobId`, `ActaJobRef` (the ref the dashboard and the API show), `ActaJobName`, `ActaNamespace`, `ActaExecutionNumber`, `ActaWorkerId`, `ActaCorrelationKey` when the job has one, and `ActaLedger`, the ledger's name, when the ledger has one.
  A line about a job names it by its ref in the message (`job (job_...)`), so a ref taken from a line opens the job in the dashboard, the API and `jobs info`.
  On a named ledger `ActaJobRef` and `ActaAlertRef` hold the address, so their value changes when the ledger is named; `ActaJobId` does not.
- With no Slack channel, alerts arrive as `Acta alert` lines carrying `ActaAlertRef`, `ActaJobRef`, and `ActaAlertKind`, so log-based alert rules can route on them.
- An outage downstream of your handlers logs one Warning per failed attempt.
  While the job retries, the Warning names the exception's type and message, `threw on attempt (2 of 5, TimeoutException: The operation has timed out.); the job retries in 30000ms.`, and the stack trace follows at Debug; the attempt that ends the job warns with its stack trace.
  To quiet a storm without losing Acta's own errors, raise the category:

```json
{ "Logging": { "LogLevel": { "Acta.WorkerRuntime": "Error" } } }
```

### Metrics

Acta publishes on one .NET meter, `Acta`: add it to an OpenTelemetry pipeline with `AddMeter("Acta")`.
Every instrument but `acta.completions.unsettled` carries a `namespace` tag; the wakeup counters carry it when the wake names one.
On a named ledger every instrument but `acta.completions.unsettled` also carries a `ledger` tag, the ledger's name.
An unnamed ledger adds none, and a host running when a deploy names the ledger adds the tag once it has read the name, at its next start at the latest.
A listener that throws loses that measurement and nothing else: the worker keeps claiming, admitting, and settling.
Each instrument declares its own unit: milliseconds for the timings, and seconds for the two lags that can run to hours, `acta.alerts.lag` and `acta.schedule.due.age`.

| Instrument | Unit | What it measures |
| --- | --- | --- |
| `acta.executions` | execution | Completed job executions, tagged by outcome: succeeded, failed, rescheduled, slept, suspended, cancelled, or paused. |
| `acta.executions.duration` | ms | Handler execution duration. |
| `acta.claims` | claim | Claim attempts, tagged by result: claimed (counted per job) or nothing-claimed, which an idle poll records too. |
| `acta.claims.duration` | ms | Time one claim call took, a wait for a pooled connection included, tagged by from: head, or watermark for a claim that starts where the full claim before it ended. A claim that failed records none. Watch head while something holds PostgreSQL's vacuum back ([PostgreSQL Vacuum Health](#postgresql-vacuum-health)). |
| `acta.steps` | step | Durable step outcomes, tagged by outcome: succeeded (the body ran), reused (answered from its record), failed, or interrupted. Measured on the handler's own flow. |
| `acta.jobs.inflight` | job | Jobs this process holds, tagged by state: claimed, executing, or finalizing. |
| `acta.completions.batch` | completion | Completions the finalizer wrote in one call. |
| `acta.completions.unsettled` | completion | Completion writes still repeating after a failure. |
| `acta.executions.fenced` | execution | Attempts stopped because a write found their job held by another execution. |
| `acta.lease.headroom` | ms | Time an attempt had left, when a renewal confirmed its lease, before its worker would stop it unconfirmed: midway between a heartbeat and the lease after the last confirmation (112.5 s at the default), so below the job row's lease. |
| `acta.recovery.passes` | pass | Recovery passes this process ran, tagged by outcome. |
| `acta.lock.release.failures` | failure | Lock releases that failed and were left to expire. |
| `acta.wakeup.publish.attempts` | publish | Wake publishes, tagged by channel and reason. |
| `acta.wakeup.publish.failures` | publish | Wake publishes the transport failed to deliver. |
| `acta.wakeup.waits` | wait | Idle waits of the claim loop and of the schedule admitter, tagged by how they returned. |
| `acta.alerts.lag` | s | How far the alert projector stood behind the database clock when a pass began. |
| `acta.alerts.projection.skips` | skip | Poison alert events the projector skipped. |
| `acta.schedule.decisions` | decision | Decisions an admission pass applied: admitted, skipped, expired, blocked, exhausted, or error. |
| `acta.schedule.lag` | ms | How far past its nominal instant an occurrence stood when it was admitted. |
| `acta.schedule.due.age` | s | How long past its evaluation instant a due schedule stood when a pass read it. |
| `acta.schedule.pass` | ms | Wall time of one admission pass. |
| `acta.schedule.stale` | group | Plan groups another writer moved first; each replans. |
| `acta.firing.start.delay` | ms | Time from a firing's admission to the first attempt that ran it, tagged by job name too. |

### Traces

Acta makes its spans on one .NET activity source, `Acta`: add it to an OpenTelemetry pipeline with `AddSource("Acta")`.
Until something listens to the source Acta makes no span and stores no traceparent.
The name matches in any case, and any other name listens to nothing without an error, so spans that never appear mean the line is missing or misspelled.

| Span | Kind | When | Parent |
| --- | --- | --- | --- |
| `enqueue <job name>` | Producer | An enqueue made inside a trace, or one that starts a trace. A batch is one span with `acta.job.count`, named `enqueue` alone when its jobs differ. | The caller's span. |
| `execute <job name>` | Consumer | Each attempt whose handler runs, from the handler's start to its end. | The span the job's correlation key names. None when the key is not a traceparent: the attempt starts a trace. |
| `step <step name>` | Internal | Each step whose body runs, through the write that records its result. A step answered from its record makes none. | The attempt's span, or one the handler opened. |

- The link from an enqueue to its attempts is the job's correlation key.
  A job enqueued with no key stores the traceparent of its enqueue span as that key (`00-<trace id>-<span id>-<flags>`), and a child given no key inherits its parent's.
  So a job tree is one trace: every attempt in it, a retry's and a child's included, is a child of the root's enqueue span, and a jobs list filtered by that key finds every job that inherited it.
- What that stores: in a traced application each job with no key of its own holds a 55-character key and one entry in `ix_jobs_correlation_key`, on `jobs` alone; an untraced application stores nothing.
  Acta references no OpenTelemetry package: the application's own tracing setup is where the source is added.
- A child of a job that has no key, such as a job a schedule created, stores its own enqueue span's traceparent, so it and its children join the trace of the attempt that enqueued it.
- A correlation key the application gives is kept, and each attempt of that job starts a trace of its own.
- A job staged in an outbox stores the traceparent of the span it was staged under, since the relay enqueues it later, and its attempts run under that span.
- A span of one job carries `acta.job.ref`, `acta.job.name`, `acta.namespace` and, on a named ledger, `acta.ledger`.
  A batch's span carries `acta.job.count` in place of the ref, and the name and the namespace only when all its jobs share them.
  An attempt adds `acta.execution.number` and `acta.outcome`, one of the outcomes `acta.executions` counts, and a step adds `acta.step.name`.
  All but `acta.outcome` and an enqueue's `acta.job.ref` are set as the span starts, where a sampler reads them.
- A failed attempt has the status Error, with the message of its failure, and so has a step that an exception failed.
  A step's span records that exception.
  An attempt's span records the uncaught exception that failed it, unless Acta threw that for a step: an interruption, or a step that changed under its own attempt.
  An attempt that failed any other way, as after `ctx.FailAsync`, an execution timeout or an input that could not be read, has the status alone.
  A step whose body ended its job with `ctx.FailAsync` or `ctx.CancelAsync` has no status: the attempt's span says how the job ended.
- Under a parent-based sampler, OpenTelemetry's default, an attempt follows the sampling decision of the trace that enqueued its job.
- What a handler traces itself, an HTTP call or a query, sits under its attempt or its step.
- The system jobs (`sys.outbox`, `sys.alerts`, `sys.retention`) make no attempt or step spans, and neither claims, heartbeats nor completion writes make any.

### Health check

`builder.Services.AddActaHealthChecks();` adds one check, named `acta`, to the host's .NET health checks, which the application maps as it maps any other: `app.MapHealthChecks("/health")`.
Each run is one overview read, the read behind the dashboard's first page, for each namespace the host runs a worker for, or one of the whole ledger on a host that runs none.

| Level | When |
| --- | --- |
| Unhealthy | The ledger did not answer the read, or a worker of this host has gone more than two heartbeat intervals with no answered beat. |
| Degraded | Work is not moving: a job is due and no worker is alive, the oldest due job has waited over a minute with nothing executing or over five minutes, or a schedule is more than five minutes overdue while not waiting for its own jobs to finish. |
| Healthy | Neither. |

- The check describes the engine and is not a kill switch.
  A probe that restarts a host on Unhealthy takes it down for a database outage no restart cures, so put the check on a readiness endpoint, never a liveness one: `AddActaHealthChecks(tags: ["ready"])` and a tag predicate on the endpoint.
  `AddActaHealthChecks(failureStatus: HealthStatus.Degraded)` reports both failures as Degraded, for a web application that keeps serving while its jobs database is away.
- A host that runs no worker, one that only enqueues, is never Unhealthy for having none, and a job that waits for a later time with no worker alive is no stall.
- A hub, which has no ledger of its own, is Healthy and reads nothing.
  The check covers the host's own ledger and none of its peers.
- The result's data are the overview's numbers under their HTTP names (`readyCount`, `oldestReadyAgeSeconds`, `executingCount`, `failedCount`, `unresolvedAlertCount` and the rest), summed over the host's namespaces, an age the longest.
  Failed jobs and open alerts are data and move no level: [alerting](#alerting) acts on them.
- Nothing is cached: every probe is that one read, whose cost grows with the due backlog and the failed count.
  Probe every few seconds, not many times a second.
- A suspended namespace admits no schedule, so its overdue schedules read as Degraded until it is resumed.

### Retention

Set retention long enough for audit, incident response, and late restarts; the rules are in [Retention](#retention).

### Process behavior on failure

| Surface | Failure shows as | Process | Action |
| --- | --- | --- | --- |
| Worker startup | A validation failure (options, clock skew, schedule time zone, alert routing in `Fail` mode) or a refusal (nothing deployed in the namespace, a version that has not deployed there, a declared job with no definition, or a configured ledger name the database's ledger does not answer to, which refuses a host with no worker too) throws from `StartAsync`. | Does not start. | Fix the configuration, run `jobs deploy`, or point the host at its own database, and restart. |
| Claimer, executors, finalizer, heartbeat | An Error log under `Acta.WorkerRuntime` (`claim iteration failed`, `heartbeat tick failed`, `executor faulted on job`, `finalizer faulted`). | Keeps running; one bad job never stops a loop. | Investigate the logged cause, usually the database; no restart needed. |
| `sys.alerts`, `sys.retention`, `sys.outbox` | A failed pass is a job failure, retried after fifteen seconds, doubling to a minute, for up to fifteen attempts; the next scheduled pass then starts fresh. An alert transport fault logs a Warning, and that delivery retries. | Keeps running. | Usually none. |
| CLI | Exit code 1 rejected, 2 not found, 64 usage, 130 cancelled. | Exits. | Read the code and stderr, then retry. |
| Dashboard and API | An Error log under `Acta.AspNetCore` and a 503 for a database or network fault, 500 otherwise, 400 for bad input. | Keeps serving. | A run of 503s means the database is down. |

### Backup and restore expectations

Acta state is application state.
Back up Acta tables with the application database they coordinate with, and restore them together when possible.

A database restore is a state rewind.
Jobs that were terminal after the backup may become runnable again after restore, while external side effects may already have happened.
This is another reason handlers need idempotency keys and reconciliation paths for irreversible side effects.

After restore, start workers normally and let recovery handle expired leases.
Validate this in a staging restore drill before relying on it operationally.

A restore also sets the lock fencing count back.
A `fence` column in the restored database goes back with it.
One kept in another database still holds a number from after the backup and refuses every holder until the count has passed it: set such a column to 0 after the restore, before the workers start.
A ledger that is dropped and provisioned again counts from 1, so the same goes for every `fence` column that outlives it.

Avoid partial restores of only some Acta tables.
Every table in the Acta schema, migration history included, is one durable system.

## Alerting

`sys.alerts` runs every minute in each worker namespace.
It turns failure events into alert rows, then delivers due alerts to channels, so an alert appears up to about two minutes after the failure.
A pass turns events into alerts for at most 30 seconds, so in a burst the projector takes at most half of one connection, and each pass sends one bounded batch.
Falling behind during a burst is lag, not loss, and `acta.alerts.lag` shows it.

### Profiles

`[Job(AlertProfile = ...)]` decides what a job's failures raise.
`OnFailure` is the default.

| Profile | Retryable failure | Terminal `Failed` | Success |
| --- | --- | --- | --- |
| `None` | nothing | nothing | nothing |
| `OnFailure` (default) | `FirstFailure` at `Warning`; `ThresholdReached` at `Error` on the Nth | `FinalFailure` at `Error` | resolves |
| `Info` | nothing | `FinalFailure` at `Info` | resolves |
| `OnFinalFailure` | nothing | `FinalFailure` at `Error` | resolves |
| `Critical` | as `OnFailure`, at `Critical` | `FinalFailure` at `Critical` | resolves |

- `Critical` is for a job whose failure somebody must see now; Acta's own jobs use it.
  `None` turns off automatic alerts only; `ctx.AlertAsync` still raises manual ones.
- A `Cancelled` job never alerts, whether an operator, `ctx.CancelAsync`, or a deadline cancelled it.
  Budget-neutral re-arms (a held concurrency key, a rate limit) do not alert either.
- Automatic alerts do not depend on the recording level: `Failures` records the failed, orphaned, terminal, and recovery transitions as `Audit` does, and under an enabled alert profile also a one-shot's success past its first attempt, so every profile fires the same at every level, and resolves the same except where [known limitations](./known-limitations.md#execution-model) say a permanent job's does not.
- On an opt-in `ScheduledDelivery.Permanent` job, use `OnFailure`: a permanent job's ordinary failures never land `Failed` (a spent budget returns it to `Idle`), so `OnFinalFailure` and `Info` stay silent for them.
  On the default `ScheduledDelivery.PerOccurrence`, a failed occurrence does land `Failed`, so `OnFinalFailure` and `Info` alert on it like any ordinary root job.

### Incidents

An automatic alert is an incident: one open row per job, kind (`FirstFailure`, `ThresholdReached`, `FinalFailure`), and reason.
A repeat on that same job folds into it and raises `occurrence_count`; that job's next success resolves it, and a later failure opens a new incident.
`ThresholdReached` fires once, when the incident's count reaches `AlertFailureThreshold` (default 3).
An alert's title and its message are each cut to 512 characters, a handler's own alert included.
The pass that raises a job's `FinalFailure` resolves the job's open `FirstFailure` and `ThresholdReached` alerts, which said it was retrying, so a job that failed for good has one open alert; one not yet sent is not sent.

A one-shot job (including each root created by a `ScheduledDelivery.PerOccurrence` schedule, the default) raises at most three alerts.
Because automatic alerts are keyed per job, a later occurrence's success on a `PerOccurrence` schedule is a different job and does **not** resolve an earlier failed occurrence's alert: that failed occurrence's alert stays open, sending a reminder every `AlertReminderInterval` (default 24 hours), until the failed job itself is restarted and succeeds or an operator resolves the alert (or retention expires it).
A `ScheduledDelivery.Permanent` job reuses one job across firings, so its incident stays open until a retry of the failing firing succeeds, a later firing succeeds at `Audit`, or an operator resolves it, reminding on the same 24-hour cadence: an alert still open is the sign that nobody fixed it.

A handler's own alert with a deduplication key folds its repeats the same way.
Each alert in the list and the single read carries its `DeduplicationKey`, and `new ListAlertsQuery("billing") { DeduplicationKey = "stock-low-bin-7" }` answers that key's alerts, open and resolved, in the namespace it must name; over HTTP it is `GET /alerts?jobNamespace=billing&deduplicationKey=stock-low-bin-7`.
A repeat at a higher severity is sent again, at once and with a fresh delivery budget; one at the same or a lower severity only counts.
Keys starting with `sys.` or `auto:` are Acta's own, and a handler that passes one gets an `ArgumentException`.

An alert of kind `Condition` reports a state Acta watches itself, such as quarantined outbox rows.
It is delivered again on the same interval while it is open, and the job that watches the state resolves it when the state ends; a success of that job does not.

### Channels and delivery

```csharp
w.AddAlertChannel("ops-slack", AlertTransportKinds.SlackWebhook,
    endpoint: builder.Configuration["Alerts:SlackWebhookUrl"]!,
    o => o.MinSeverity = AlertSeverity.Warning);
```

- Route a job with `[Job(AlertChannelName = "ops-slack")]`.
  Without one it goes to the namespace's implicit `default` channel, which logs, so failures reach the logs with no setup.
  `RunbookUrl` on the job travels with the notification.
- The built-in transports are `log` and `slack-webhook`; a custom one is an `IAlertTransport` registered in DI, and a channel names it by its `TransportKind`: `builder.Services.AddSingleton<IAlertTransport, PagerTransport>()`, then `w.AddAlertChannel("on-call", "pager", endpoint: "pager://on-call")`.
  Its `SendAsync` gets the notification and the target (`AlertTarget.ChannelName`, the endpoint) and answers `Delivered`, `Retryable` or `Permanent` rather than throwing.
  Endpoints and credentials stay in configuration and are never stored in the database.
- A send has ten seconds.
  One that has not answered by then is cancelled, given up, and retried on the delivery backoff, and its channel is not asked again in that pass, so an endpoint that never answers costs a pass ten seconds however many alerts it has queued.
  Those alerts stay due, and the pass reads on past them to the alerts of every other channel.
  A pass that has spent thirty seconds, as three such endpoints make it, leaves the alerts it did not reach for the next pass a minute later.
- A channel's `MinSeverity`, or `Enabled = false`, suppresses delivery.
  A channel the namespace does not configure fails delivery, and `AlertChannelValidationMode` checks every definition's routing at startup.
- A failed send retries for a few minutes, about five attempts, and then settles `Failed`.
  Delivery is at least once.
  Resolving an alert before it is sent cancels the send and settles it `Suppressed`, the word a severity floor uses too.
  So does a failure the job recovered from before the projector read the recovery: a failed attempt followed by a success inside the projection lag gives an alert held unsent while that success waits to be read, and the next pass resolves it.

### Operator surface

`IJobs.Alerts` lists, reads, acknowledges, and resolves alerts, as do the dashboard and `POST /alerts/{alertRef}/acknowledge|resolve`.
Acknowledging does not stop reminders; resolving does.
Neither changes the job.
An alert is deleted with its job by retention, and otherwise ages out on `JobsOptions.Retention`.
The how-tos `402-alerts`, `403-alert-channel`, `405-real-alert-routing`, `406-automatic-failure-alerts`, and `411-alert-escalation` run each part.

## What happens if…

Failure-mode answers for operators and handler authors.
Start a single-job investigation with `<app> jobs explain <job-ref>` or the job's page in the dashboard; use this page to understand the expected transition and the application responsibility behind it.

### …a worker crashes before starting the handler?

The claim already moved the job to `Executing` under the worker lease.
After the lease expires, the next recovery pass returns it to `Ready` while retry budget remains, or marks it `Failed` when the budget is exhausted (a permanent job returns to `Ready` for another attempt of its firing while budget remains, and to `Idle` with the firing settled `failed` once it is spent).
No handler side effect occurred, but the lost attempt counts against the budget like any other crashed attempt.

### …a worker crashes while the handler is running?

The lease expires and recovery makes the job runnable again within budget, on the first recovery pass after the lease lapses: about seven minutes after the crash at worst with the default heartbeat.
Bare handler code may run again.
Succeeded durable steps return their stored results; an in-progress step whose outcome was not recorded follows its configured semantics.

External systems are not rolled back.
Use idempotency keys, reconciliation, or carefully selected at-most-once steps when duplicate execution is worse than an ambiguous outcome.

### …the external call succeeds but Acta cannot record completion?

The same attempt keeps writing the completion, on a one-second-to-thirty-second curve, until it lands or the worker stops; the row stays Executing under a lease the heartbeat renews, and the external call is not repeated by that worker.
A worker that dies mid-repeat hands the row to recovery for a new attempt, and that attempt can repeat the call.
So does a database outage longer than the lease (180 s by default): the heartbeat cannot renew either.
When the database returns, a completion this process kept repeating usually lands first, since the completion checks the lease's holder and not its expiry; a row whose attempt was lost with its process, or whose completion a recovery pass beats, is reclaimed and re-run under the failure budget, which on its last attempt can land a job Failed whose work had succeeded.
This is the central at-least-once boundary.
Pass a stable business idempotency key to the external system or reconcile its state before repeating the side effect.

### …the database is unavailable?

Workers cannot claim, heartbeat, checkpoint, or complete durable work without SQL.
A heartbeat the database did not answer is asked again within a quarter of the interval, about 11 seconds at the default, or at once when the failed call itself took longer; the first one answered renews the worker's leases as any heartbeat does.
A running attempt lasts through the outage until its worker cancels it unconfirmed: at the default, 112.5 s after the worker sent the last renewal the database answered.
A handler that stops on that cancellation ends a failed attempt: the worker records it once the database answers, or recovery reclaims the job once its lease has lapsed, and the job retries as after any failure.
A handler already inside an external call may still affect that external system before its next Acta write fails.
After SQL returns, inspect expired leases and let recovery reconcile them; do not assume database recovery also reversed external effects.

### …a signal arrives before the handler starts waiting?

The signal value is stored in the named checkpoint.
When the handler later calls `WaitSignalAsync` with the same name, it reads the stored value without suspending, and the value stays set: a replay or a later wait on that name reads it again.
A signal keeps its first value: a repeat raise with that value answers `already-in-state` and one with another value `rejected`, as a raise at an expired wait does, and none of them writes anything.
A signal sent to a terminal job is rejected, unless it repeats the value the signal holds, which answers `already-in-state`; a signal sent to a paused job is stored but does not resume the job until the job itself is resumed.
To give a finished job's signal another value, clear it (`jobs clear-signal`, or `DELETE /jobs/{jobRef}/signals/{name}`), restart the job, then raise it; a permanent job's signal clears between firings too, a live job's clear is `rejected` with reason `job-not-finished`, and a system job's with `system-job`.

### …a signal never arrives?

An unbounded `WaitSignalAsync` suspends the job indefinitely, and retention never touches a suspended job, only terminal ones.
When "never" is a real possibility, bound the wait: `WaitSignalAsync(name, timeout)` resumes the handler with a `TimedOut` outcome on expiry, for workflows that expire or compensate explicitly, and the outcome's `ThrowIfTimedOut()` fails the job at once, with no retry and no budget spent, so the row lands terminal and ages out normally.
The deadline is stamped on the checkpoint when the wait first arms and is never extended: worker downtime, restarts, and replays all count against it.
A restart of the failed job reopens the wait under a fresh bound; a wait bounded by an instant, `WaitSignalAsync(name, until)`, meets that instant again and times out at once.

### …a child never finishes and the parent is waiting on it?

`WaitChildAsync(child, timeout)` resumes the parent with `TimedOut` and cancels the unfinished child and its descendant subtree; the parent stays active and decides what happens next.
A group is the same story under one clock: the bounded `WaitChildrenAsync` and `MapAsync` spend a single persisted deadline across all members: completed children keep their outcomes, only the unfinished ones are cancelled, and the at-least-once shape below covers each of those cancellations the same way.
Two limits remain.
The subtree cancellation is initiated by the parent's resumed attempt, so it is at-least-once like everything else: a crash between the durable expiry and the cancellation re-runs it on replay, and a parent that goes terminal without ever replaying leaves its children running, which is what parent death has always meant in Acta.
And an expired wait is terminal for its name: a replay that reaches an unbounded `WaitChildAsync` over an already-expired latch resumes with the `TimedOut` outcome rather than parking forever on a wait that can no longer complete, and an unbounded `WaitSignalAsync` there fails the job with the timeout.

### …a sleeping or signal-waiting job has no worker?

The wait occupies no executor.
A timer remains durable until due; a signal wait remains durable until raised.
Once the job becomes `Ready`, a live worker of the namespace whose build carries the handler must claim it.
Explain and the Workers page show whether that capacity exists.

### …the application deploy removes a handler that queued jobs still need?

Stored rows keep their durable job name.
They are not rewritten to another handler.
Keep the old handler in the build until runnable/waiting rows drain or expire, or deploy a compatible/versioned migration plan.
Search retained failed jobs too: an operator restart can make them runnable again.

A worker that claims such a job hands it straight back.
Claims are selected by namespace, not by what a process can run, so during a rolling deploy either version can claim either version's jobs.
A worker with no handler for a claimed job returns it to `Ready` with the lease cleared, no failure charged and no retry consumed, due again one safety-poll interval later, in whole seconds rounded up, and stops claiming that definition for the rest of its process life; the first hand-back logs a warning naming the job ref and definition id, and the rest of the same claimed batch log nothing.
Under `Audit` recording the hand-back writes a `job.execution-yielded` row and a `job.rescheduled` row that says no handler is deployed, each with the definition in its `definition_id`; under `Failures` it writes nothing, because nothing failed.
A job whose definition no live worker carries sits `Ready` without progressing, and its definition page shows it `Active` with queued work and no worker that carries it; the fix is to redeploy a build that carries the handler, or to retire the definition from the dashboard, which cancels its parked jobs.
Removing a handler from a deploy never cancels anything by itself; see [Production § rolling deploys](#rolling-deploys).

A retire cancels the parked jobs in passes before it answers, and the passes run on when its caller stops waiting.
Passes a crash cut short run when the definition is retired again: the retire answers Applied and cancels what is left.

A permanent job (`ScheduledDelivery.Permanent`) follows the same rule.
A deploy that drops every schedule of one leaves it `Idle` with nothing due, and a deploy that brings a schedule back puts the schedule in front of the admitter again.
A deploy that adds a `[Schedule]` to a `ScheduledDelivery.Permanent` definition registers the permanent job beside any ordinary job of that name (a default `PerOccurrence` definition registers no permanent job and creates a fresh `Occurrence` root on each firing): the permanent job carries no idempotency key, so an ordinary job keyed by the job name is unrelated to it.
See [Scheduling and calendars](./scheduling.md).

Retiring a permanent job's definition leaves the job inert instead of cancelling it: a firing admitted and not yet claimed settles cancelled and the job returns to `Idle`, a paused one stays paused, and a cancelled one stays cancelled.
An attempt already running returns the job to `Idle` when it succeeds or spends its failure budget; any other landing (a retry, a wait, a handler's pause or failure) lands cancelled.
The job refuses a manual firing while the definition is retired.
A deploy by a build that declares the definition again retimes its schedules from now, so the job fires at the first occurrence after the comeback and the retired interval is not caught up.

### …a checkpoint name changes during a deployment?

The new name is a different step, variable, signal, or timer.
A step can repeat, a variable can appear absent, or a signal can wait on a name that old producers never raise.
Follow [Renaming a step, variable, signal or timer](./developer-guide.md#renaming-a-step-variable-signal-or-timer) and treat the change as a data migration, not a refactor.

### …the service is down across scheduled occurrences?

The schedule's misfire policy decides the missed occurrences when the admitter next evaluates it: `Skip` moves past them, `CatchUpOnce` runs one coalesced catch-up firing, `CatchUpLatest` runs the latest, and `CatchUpAll` admits every one in order: one per settlement on a permanent job, and under `PerOccurrence` delivery as many root jobs at once as `MaxOutstanding` allows.
An occurrence less than a minute overdue counts as due rather than missed, and neither a deploy nor a worker start decides anything: a deploy writes the declaration and leaves every occurrence to the running fleet's admitter.
See [catch-up, misfire, and expiration](./scheduling.md#catch-up-misfire-and-expiration).

### …an operator restarts a failed or cancelled job?

Restart re-arms the same job and keeps its input and event history.
Succeeded durable steps still do not rerun unless state was explicitly reset, but bare handler code and incomplete steps can run again, and a failed at-most-once step runs again.
An interrupted at-most-once step still throws until the handler reconciles it.
The dashboard's confirmation and `jobs restart` name the failed at-most-once steps among the job's newest steps, but the answer to `POST /jobs/{jobRef}/restart` names none, so its caller first reads every page of `GET /jobs/{jobRef}/steps` and reconciles each step whose status is `failed`.
The dashboard sends the restart with the version the page showed when its confirmation opened, so a job whose version moved since answers a version conflict and is not restarted; a caller of the route gets the same by passing `expectedVersion`.
Fix or understand the original cause before confirming restart.

### …the dashboard backend goes offline?

The dashboard shows its offline banner and cached rows may remain visible, but controls and fresh reads cannot complete.
Treat SQL/API availability as unknown until the backend recovers; do not infer that a clicked action applied unless its response said `applied` and the refreshed timeline confirms the event.

### …an alert cannot be delivered?

The alert row remains queryable independently of transport delivery.
Inspect `delivery_status`, the configured channel registry, and worker logs.
Acknowledge means an operator has seen the alert; resolve means the incident is considered settled.
Neither action changes the underlying job.

### …the database is restored from backup?

Acta state rewinds to the backup point; external systems do not.
Work that completed after the backup can appear runnable again, and signals or operator actions after the backup can disappear.
Run a reconciliation before releasing workers, using stable external idempotency keys and the restored timeline as evidence, not as proof that external effects did or did not happen.

## Troubleshooting

Use this section when a job, worker, or the dashboard is not behaving as expected.
The sections above have fuller SQL examples; this one points to the first checks.

For consequence-first answers: worker crash, database outage, early signal, removed handler, schedule downtime, or restore: see [What happens if…](#what-happens-if).

### Start With `jobs explain`

For any single stuck, waiting, or failed job, run `<app> jobs explain <job-ref|id:n>` first.
It reads the same `jobs_state` / lease / worker / checkpoint / step / event rows the checks below describe, in one consistent snapshot, and states in plain English where the work is, why it moved there, and the next action (raise a signal, wait for crash recovery, resume, restart, or inspect the timeline).
The manual checks below are for triaging many jobs at once, confirming what `explain` reports, or when you only have SQL access.
A job's page in the dashboard opens with the same account.

`jobs explain` diagnoses Acta's durable state.
It can tell you which steps completed, which wait is active, what the latest recorded reason was, and what operator actions are available.
It cannot predict arbitrary user code, external system state, or whether a non-idempotent side effect already happened outside Acta.

Sample outputs for a suspended, an expired-lease, a failed, and a succeeded job are in [Operator guide § built-in control CLI](#built-in-control-cli).

### A Job Did Not Start

Start with `acta.jobs_view` so names and status values are decoded:

- `job_status`: a claim takes `ready` jobs, and a `suspended` job whose `next_run_at_utc`, its wait's timeout, is due.
  A `blocked` job waits behind the earlier unfinished job in its `lane_name` and goes `ready` when that one settles.
  `jobs explain` on it names the job that holds the lane up and that job's status.
- `next_run_at_utc`: delayed, slept, rescheduled, and permanent jobs may be ready but not due yet.
- `namespace_name`: workers only claim inside their own namespace.
- `definition_name`: a deploy must have written the matching definition in that namespace (`jobs deploy`).

If you need raw storage state, `jobs_view` is built from the job's `jobs_state` row (1:1 with `jobs` by `job_id`).

Then check workers:

- `acta.workers_view.worker_status`
- `acta.workers_view.last_seen_at_utc`
- the worker process logs
- whether the process calls `AddWorker<TManifest>()`: one that only enqueues runs no worker

For query shapes, see [Common queries](#common-queries).

### A Lower Priority Runs First On SQL Server

A claim takes jobs of a lower priority while higher ones are due in the same namespace ([Ordering](./known-limitations.md#ordering)).
On SQL Server 2022 and later, with Query Store on, which is its default for a new database, a hint on the claim's query pins the order the query writes.
Run this in Acta's database, with your schema's name in place of `acta`, after the workers have claimed at least once:

```sql
DECLARE @id bigint;
DECLARE ids CURSOR LOCAL FAST_FORWARD FOR
    SELECT q.query_id
    FROM sys.query_store_query AS q
    JOIN sys.query_store_query_text AS t ON t.query_text_id = q.query_text_id
    WHERE q.object_id = OBJECT_ID(N'acta.claim_jobs')
      AND t.query_sql_text LIKE N'%INSERT INTO @candidates%';
OPEN ids;
FETCH NEXT FROM ids INTO @id;
WHILE @@FETCH_STATUS = 0
BEGIN
    EXEC sys.sp_query_store_set_hints @query_id = @id, @query_hints = N'OPTION (FORCE ORDER, MAXDOP 1)';
    FETCH NEXT FROM ids INTO @id;
END;
```

The hint stays through restarts and recompiles, and a later migration of the routine is not held up by it.
On an older server `EXEC sp_recompile N'acta.claim_jobs';` drops the plan, and SQL Server can compile such a plan again.

### A Job Is Stuck In Executing

`executing` is a lease-owned state.
Check `acta.jobs_view.leased_by_worker_id` and `lease_expires_at_utc`, then check `acta.workers_view.last_seen_at_utc`.

If the worker is gone, crash recovery reclaims expired leases on its next pass and moves the job back to `Ready` while retry budget remains.
If the worker is alive, inspect handler logs and the job's event timeline.

For the live crash/reclaim path, run [`../anvil/Anvil/`](../anvil/Anvil/).

### A Job Is Suspended

`Suspended` usually means the handler is waiting on `ctx.WaitSignalAsync(...)`.
Check pending signal `checkpoints` (kind `signal`) and raise the expected signal through `IJobs.RaiseSignalAsync`, the CLI, or the HTTP signal endpoint if controls are enabled.

Sleep and reschedule waits are timer-based.
Check timer `checkpoints` (kind `timer`) and `next_run_at_utc` for the due instant.

A bounded wait tells you when it gives up: `Explain` prints "times out at" with the deadline, the checkpoint's `due_at_utc` carries it, and the suspended row's `next_run_at_utc` is non-null: the job will wake itself.
A suspended row with `next_run_at_utc` NULL is an unbounded wait and wakes only on a raise.
To put a bound on a job stranded under code that has since gained one, reschedule it once: the re-entered wait arms the new deadline on a checkpoint that never had one.

### A Job Is Paused

Pause is sticky.
A paused job does not auto-resume unless the paused object is a schedule pause with an `until` timestamp.
Resume a paused job with `IJobs.ResumeAsync`, the CLI, or an enabled dashboard control endpoint.

Schedules have their own control surface through `jobs.Schedules`; pausing a schedule is distinct from pausing the job itself.

A permanent job whose schedules are all paused, exhausted, or removed by a deploy sits `Idle` with nothing due, and fires again by itself once a schedule offers a run.
A per-occurrence schedule has no permanent job: its roots are jobs of kind `occurrence` with the schedule as provenance, and `schedules_view` shows how many are outstanding against `max_outstanding`.
See [Scheduling and calendars](./scheduling.md).

### A Job Keeps Retrying Or Failed

Read the event timeline.
Job status tells you where the row landed; `events` explains why it moved.
For step-specific failures, inspect `steps` as well.

Common causes:

- the handler threw and retry budget remains
- `MaxAttempts` was exhausted
- `ExecutionTimeout` cancelled the attempt
- a handler called `ctx.FailAsync(...)`
- a worker lost its lease and maintenance reclaimed the attempt
- an external cancel cascaded from a parent

The code tables in [`code-families.md`](./reference/code-families.md) define status, event, reason, and execution outcome codes.

### A Signal Did Not Release A Job

Check the signal name and target identity:

- A signal name is a data name (`[a-z0-9][a-z0-9_-]*` segments joined by `.`, without leading or trailing `-` or `_`), trimmed and lowercased, so `Payment.Received_1` and `payment.received_1` are one signal.
  It is scoped to one job.
- A terminal job rejects new signals.
- A paused job records the signal but stays paused.
- A raise that arrives at or after a bounded wait's deadline releases nothing, whether or not the job has woken yet: it answers `Rejected` with the reason `wait-expired`, which code compares with `SignalRejectionReasons.WaitExpired`, or `job-finished` once the job has finished.
- HTTP signal endpoints require controls to be enabled and the same confirmation as other control requests: the header `X-Acta-Control: true`, a JSON content type, or a `Bearer` authorization header.
  It is the cross-site request forgery barrier, not authentication.

The handler resumes when it is claimed again, so also check worker liveness and `next_run_at_utc`.

### An Outbox Row Is Not Reaching Acta

If a producer staged an `acta_outbox` row and no Acta job appeared, check the relay before the row:

- A worker must register the source with `worker.AddOutboxRelay(...)`; without it, `sys.outbox` never runs and no row is claimed.
- `sys.outbox` runs on a five-second cadence and sends no cross-database wakeup, so a few seconds of delay is normal.
  After a worker crash the whole source waits, pending rows included, until recovery reclaims `sys.outbox` itself on the first pass after its lease lapses (three to about seven minutes at the default heartbeat); the rows the dead worker had claimed come back with it.
- Connectivity and table-shape problems fail inside `sys.outbox` and raise a `Critical` alert rather than blocking unrelated jobs.
  Check `acta.alerts_view` and the `sys.outbox` event timeline.
- A row the relay could not deliver is quarantined in place (`outbox_status_code = 90`) and excluded from claims.
  The pass still succeeds, and one critical alert for the namespace (deduplication key `sys.outbox.quarantine`, kind `Condition`) stays open while the source holds quarantined rows and is delivered again every `AlertReminderInterval`: acknowledge it rather than resolve it, since a pass that finds rows and no open alert opens it again, and the first pass that finds none resolves it.
  Requeue or discard it through `IJobs.Outbox`, `POST /outbox/{jobNamespace}/requeue` or `/discard`, or the dashboard's outbox panel; the [quarantine SQL recipes](#quarantined-outbox-rows) are the unaudited fallback.
  A quarantined row has left its lane, so the rows staged behind it went on: a requeued row is delivered after the ones that passed it, and holds back only the rows of its lane that are still pending.
  Nothing restores that order, so where the handlers depend on it, look at what the later rows' jobs did before you requeue.
  A command that names its rows in `jobRefs` changes those rows and no other.
  A requeue without `jobRefs`, or a discard with `"all": true`, takes every row quarantined when the relay pass applies it, which can be more rows than when it was sent.
  The pass writes one event on the relay job, `outbox.requeued` or `outbox.discarded`, with the reason, the count of rows it changed, and at most ten of their refs; list the rows first when the full set matters, since a discarded row is gone.
  The dashboard's outbox panel reads the quarantined rows as its dialog opens and names exactly those, a thousand at a time; on a host that runs no relay for the namespace it cannot list them, so it offers a requeue of every row and no discard.
  A discard names its rows in `jobRefs` or sends `"all": true`, exactly one, and answers 400 for neither or both, so leaving the refs out never deletes every row; `IOutbox.DiscardAsync` takes the same choice, `jobRefs` or `all: true`, and throws `ArgumentException` otherwise.
  Recoverable rejections (for example an unknown route) quarantine after the failure threshold; malformed or oversize rows quarantine at once, and so does a row whose `job_ref` already names a different job.
  A pass applies parked requeues before parked discards, so a discard parked beside a requeue of the same row finds it pending again and deletes nothing; its event says `0 row(s)`.
- Resolve the resulting job by the row's `job_ref`, which is the job's ref: `IJobs.GetAsync` with it answers the job, and a null result means the request has not been relayed yet, not that it was lost.
  A row staged with an idempotency key that a job already holds is deduplicated onto that job, found with `JobLookup.ByIdempotencyKey(ns, key)`.

Background: [Transactional enqueue and the external outbox](./developer-guide.md#transactional-enqueue-and-the-external-outbox).

### An Enqueue Throws About An Ambient TransactionScope

An Acta-owned call (a normal enqueue, a maintenance write, any owned path) opening a connection inside an active `System.Transactions.TransactionScope` fails fast:

```text
An ambient System.Transactions.TransactionScope is active, and Acta-owned connections never enlist in one.
```

Acta-owned connections never enlist in an ambient transaction, because a second connection in the scope would force distributed-transaction escalation the providers cannot honor.
Rewrite to one of the two atomic paths: pass the open transaction to the transactional `IJobs` enqueue overload (same database), or stage through `AddToActaOutboxAsync` on your provider transaction (different database).
If you deliberately want an independent Acta commit inside a scope, wrap the call in `TransactionScope(TransactionScopeOption.Suppress)`.
The caller-transaction overloads and the staging primitives are unaffected: their transaction is supplied explicitly.
See [Transactional enqueue and the external outbox](./developer-guide.md#the-external-outbox).

### The Dashboard Or API Is Not Reachable Remotely

`MapActa(...)` and `MapActaApi(...)` are local-only by default.
Remote clients receive 403 until the host sets `LocalOnly = false` and either sets `RequirePermissions` or adds ASP.NET Core authorization through `ConfigureEndpoints`.
A 403 titled `This Acta endpoint carries no authorization` means the endpoint has neither: check that the hook requires authorization, since a fallback policy alone does not count, and that no `AllowAnonymous` covers the endpoint.
A browser on the same machine also gets 403 when it names the machine rather than `localhost` or an IP address: local-only accepts only those host names.

Mutating controls are also disabled by default.
Enable them explicitly with `EnableControls = true` and keep authorization on the mapped endpoint group.

### The CLI Did Not Run A Worker

When an Acta host starts with `jobs` as the first argument after any host switches, it runs the built-in CLI verb and exits.
No worker loop starts.
This is intentional.

Every verb but `migrate` expects a provisioned schema, and only `deploy` writes the catalog: a worker start writes no definition or schedule.

### The Generated Manifest Type Does Not Resolve

`CS0246: The type or namespace name 'ShippingJobs' could not be found` on the `j.AddWorker<...>` line means the generated manifest exists but is not in scope, or has another name.
The generator names it from the namespace the project declares plus `Jobs` (`[assembly: JobNamespace("shipping")]` gives `ShippingJobs`), and emits it into the project's root namespace, while top-level statements live in the global namespace.
A project with jobs and no `[assembly: JobNamespace]` line gets no manifest: the build reports `ACTA0154` first, and adding the line it names clears both errors.
A class that declares `[JobNamespace("cards")]` gets a manifest of its own, `CardsJobs`, beside the project's.

Add `using <RootNamespace>;` at the top of `Program.cs`, or fully qualify the type.
A project name that is no C# namespace is spelled as one, so a project named `order-service` needs `using order_service;`.
If the name still surprises you, check the `[assembly: JobNamespace]` line and the `RootNamespace` property in the project file; a name that already ends in `Jobs` gets `Manifest` appended instead, so `"test-jobs"` gives `TestJobsManifest`.
A build with no `[Job]` methods at all generates no manifest, and the same error then means the attribute is missing, not the `using`.

### `IdempotencyKey` Is An Ambiguous Reference

`CS0104: 'IdempotencyKey' is an ambiguous reference between 'Acta.IdempotencyKey' and 'MyApp.Models.IdempotencyKey'` means the application has a type of that name and one file imports both namespaces.
Say once, in a file of its own such as `Usings.cs`, which of the two the bare name is:

```csharp
global using IdempotencyKey = MyApp.Models.IdempotencyKey;
```

An alias wins over every imported namespace.
Acta builds a key with `ActaKey`, as in `ActaKey.From("acme", "invoice", 42)`.
`Acta.IdempotencyKey` is its older class, which 1.2 deletes, and the clash goes with it; `o.IdempotencyKey("...")` on an enqueue is a method and stays as it is.
The same line cures any other name the application and Acta both have.

## SQL recipes

These recipes are Postgres-flavored against the default `acta` schema; on SQL Server, bracket identifiers as needed and replace interval arithmetic with `DATEADD`; on SQLite, write `acta_` for `acta.` (the view is `acta_jobs_view`) and write `now()` as `strftime('%Y-%m-%dT%H:%M:%fZ', 'now')`, with an interval as its modifier (`strftime('%Y-%m-%dT%H:%M:%fZ', 'now', '-1 hour')`): a SQLite view shows its `_utc` columns as ISO 8601 UTC text, which compares in time order, while the ledger tables keep Unix epoch milliseconds.
The first recipe enqueues a job (a write, through the installed routine), the outbox recipes repair the producer's table, and the ledger recipe edits the `ledgers` row; the rest are operator/debugging reads.

For reads, start with the curated operator views: `acta.jobs_view`, `acta.events_view`, `acta.checkpoints_view`, `acta.steps_view`, `acta.schedules_view`, `acta.alerts_view`, `acta.workers_view`, `acta.definitions_view`, `acta.calendars_view`, and `acta.tags_view`.
Views expose name-only decodes for common job codes (`job_status = 'failed'`) and keep the raw `*_code` columns beside them.
They are the stable read surface; the storage tables are not.
Runtime code does not depend on them.

[`data-model.md`](./reference/data-model.md) documents every storage table, and [`code-families.md`](./reference/code-families.md) remains the full decoder ring for descriptions and less common codes.

### Foreign-key policy

Every foreign key is NO ACTION.
Acta enforces one where the referenced row can be deleted:

- A job's state row, its alerts and its schedules to the job: `jobs_state`, `alerts` and `schedules` to `jobs`.
- A schedule's state row to the schedule: `schedules_state` to `schedules`.
- A job's state row to its lane: `jobs_state` to `lanes`.

Retention deletes those rows before the job, a schedule's state row before the schedule, and a lane only once no job references it.
A job row deleted by hand is refused while its state row stands.

A configuration row is also keyed to its owner: `schedules` to its definition and its tenant, and `workers` and `calendars` to their namespace.

Never enforced, by design:

- A job's `steps` and `checkpoints`: a key would put a check on every step and every wait.
  Retention deletes them with the job, and its `tags` too, which name their subject by kind and id; conformance checks that nothing is left.
- Any other reference to a namespace, a definition or a tenant.
  Those rows have no delete surface, so a key to one could refuse only a delete made by hand, and the operation that writes the reference resolves it in its own transaction.
  On PostgreSQL a key's check also holds a share lock on the referenced row until the writing transaction ends, so every open enqueue would hold its namespace's row.
- Audit rows (`events`): audit outlives its subjects.
  Queries against them must use the event's own columns, never an inner join to a possibly-purged row.
- Ephemeral/operational references (`locks.job_id`, `jobs_state.leased_by_worker_id`): reaped by their own lifecycles.
- Lineage self-references (`jobs.parent_job_id`, `jobs.lineage_root_job_id`): enqueue checks the parent, and retention deletes a job only once it has no children left, so a parent outlives them.
  The two columns carry no key, and a dangling one, left by a row removed by hand, is tolerated everywhere.

Every unenforced reference must be write-time validated by its operations and covered by conformance tests.
New hot-path tables must justify any FK in review.

### Enqueue A Job

Creating work from SQL is a write, so call the installed `enqueue_job` routine instead of hand-writing `INSERT`s.
You pass the **namespace name and the job name** (the `[Job("...")]` name); the routine resolves the definition, stamps the job ready, and writes the `jobs` and `jobs_state` rows in one transaction.

**Postgres** (and **YugabyteDB**): a set-returning function; call it with named arguments:

```sql
SELECT job_id, job_ref, action  /* action: 1 inserted, 2 idempotency-deduped */
  FROM acta.enqueue_job(
    p_namespace_name => 'billing',
    p_job_name       => 'send-invoice',
    p_input          => convert_to('{"invoiceId":42}', 'UTF8')
  );
```

**CockroachDB**: named arguments (`=>`) are not supported in function calls, so pass arguments positionally with `p_job_ref` first (`gen_random_uuid()` or a specific UUID), followed by namespace, job name, and trailing optional parameters in the routine's parameter order:

```sql
SELECT job_id, job_ref, action  /* action: 1 inserted, 2 idempotency-deduped */
  FROM acta.enqueue_job(
    gen_random_uuid(),
    'billing',
    'send-invoice',
    NULL, NULL, NULL, NULL,
    convert_to('{"invoiceId":42}', 'UTF8')
  );
```

On CockroachDB, direct-SQL calls for a laned job (whether the call or the definition names the lane) or a child (`p_parent_job_id` / `p_parent_execution_number`) require a `READ COMMITTED` session or transaction.

**SQL Server**, a stored procedure; tags arrive through a table-valued parameter that has no default, so declare an empty one even for a tag-free enqueue:

```sql
DECLARE @tags acta.enqueue_tags;
DECLARE @payload varbinary(max) = CAST('{"invoiceId":42}' AS varbinary(max));
EXEC acta.enqueue_job
    @p_namespace_name = 'billing',
    @p_job_name       = 'send-invoice',
    @p_input          = @payload,
    @p_tags           = @tags;
```

The optional parameters keep their column names: `p_idempotency_key`, `p_correlation_key`, `p_job_priority_code_override`, `p_input_format_id`, `p_concurrency_key`, `p_next_run_at_utc` or `p_delay_seconds`, `p_parent_job_id`, `p_tenant_name` with `p_tenant_override`, and `p_lane_name`.
With the default json format, `p_input` must be exactly one strict JSON value.
The routine does not check it, so a malformed row stores, fails its handler's deserialization, and reads back over HTTP as `application/octet-stream` with `X-Acta-Payload-Format: 1` (all payload reads stream raw bytes as `application/octet-stream` with `X-Acta-Payload-Format`).
Postgres takes tags as the three arrays `p_tag_name`, `p_tag_value`, and `p_tag_value_search`.

The routine stores what it is given, where the API canonicalizes first.
Pass every name (namespace, job, tenant, lane, tag) as it is stored, which is lowercase, and every key as the API would take it: trimmed of surrounding whitespace, with no NUL character or unpaired surrogate, within the API's limit of 128 UTF-16 units, since SQL Server cuts a longer value to its column's width without an error, and for an idempotency key not starting with `sys.`, which the engine's own keys use.
On SQL Server pass a key as `nvarchar` (an `N'...'` literal): a `varchar` value takes the database's code page, which turns every character outside it into `?`.
A key the API would refuse is stored, deduplicates, runs, and reads back as stored, but the API cannot look it up or filter by it.
A key that is empty or only spaces is refused: pass `NULL` for no key.
A priority must be one of the bands 10, 50, 70, 90, and 100; any other is refused, since a job between two bands would never be claimed.
`p_tag_value_search` is the tag's value trimmed and upper-cased, which is what the API's tag filters compare.
On PostgreSQL the two small integers need a cast, as in `p_job_priority_code_override => 70::smallint`.

SQLite has no callable enqueue routine; enqueue through the application (`IJobs.EnqueueAsync`).

### Recent Jobs

```sql
SELECT job_id, job_ref, namespace_name, definition_name, job_status, failure_count, next_run_at_utc, input_format, input_text, result_format, result_text, created_at_utc
  FROM acta.jobs_view
 WHERE namespace_name = 'billing'
 ORDER BY created_at_utc DESC
 LIMIT 50;
```

`input_text` and `result_text` decode only `json` payloads, as UTF-8 on every provider.
Binary and custom formats stay opaque: the format columns tell you why the text column is `NULL`; inspect those payloads through application code.

### Backlog By Definition

```sql
SELECT namespace_name, definition_name, COUNT(*) AS ready_count, MIN(next_run_at_utc) AS oldest_due_at_utc
  FROM acta.jobs_view
 WHERE job_status = 'ready'
 GROUP BY namespace_name, definition_name
 ORDER BY ready_count DESC, oldest_due_at_utc;
```

Use this when work is not draining.
If backlog exists but workers are alive, compare executor count, claim batch, DB capacity, and whether jobs are due yet.

### In-Flight Jobs And Owners

```sql
SELECT job_id, job_ref, namespace_name, definition_name, job_status, leased_by_worker_id, leased_by_worker_host_name, lease_expires_at_utc
  FROM acta.jobs_view
 WHERE job_status = 'executing'
 ORDER BY lease_expires_at_utc, job_id;
```

If the worker is gone and the lease has expired, crash recovery reclaims the job on its next pass, within one more lease.

### Event Timeline

```sql
SELECT e.event_id, e.created_at_utc, e.event, e.execution_number, e.duration_ms, e.wait_ms, e.event_message, e.actor, e.details_format, e.details_text
  FROM acta.events_view e
  JOIN acta.jobs_view j ON j.job_id = e.entity_id
 WHERE e.entity = 'job' AND j.job_ref = :job_ref
 ORDER BY e.created_at_utc, e.event_id;
```

`:job_ref` takes the form [Common queries](#common-queries) gives for each provider.
The join needs the job's row, and events outlive it: once job retention has removed the row, read the job's remaining events by its internal id, which its event rows (`entity_id`) and its attempts' log scope (`ActaJobId`) carry.

```sql
SELECT e.event_id, e.created_at_utc, e.event, e.execution_number, e.duration_ms, e.wait_ms, e.event_message, e.actor, e.details_format, e.details_text
  FROM acta.events_view e
 WHERE e.entity = 'job' AND e.entity_id = :job_id
 ORDER BY e.created_at_utc, e.event_id;
```

`events_view` is a readable event history, not a rollup.
The `jobs_view` row tells you where work is now; events tell you why it moved.
`actor` names who performed an operator action, and is null on what the engine or a worker did.
On the event a worker writes when an execution ends, `duration_ms` is how long its handler ran and `wait_ms` how long it sat due before the worker claimed it, from the instant that execution came due to its claim on the database clock; an orphaned execution's event carries neither.
`details_text` decodes `json` event details, the machine-readable facts; binary and custom details payloads stay opaque.

### Recent Terminal Failures

```sql
SELECT job_id, job_ref, namespace_name, definition_name, failure_count, modified_at_utc
  FROM acta.jobs_view
 WHERE job_status = 'failed'
   AND modified_at_utc > now() - interval '24 hours'
 ORDER BY modified_at_utc DESC;
```

Follow with the event timeline for the specific `job_ref`.

### Suspended Jobs Waiting On Signals

```sql
SELECT c.job_id, c.job_ref, c.namespace_name, c.definition_name, c.checkpoint_name AS signal_name, c.checkpoint_status, c.value_format, c.value_text, c.modified_at_utc
  FROM acta.checkpoints_view c
  JOIN acta.jobs_view j ON j.job_id = c.job_id
 WHERE j.job_status = 'suspended'
   AND c.checkpoint_kind = 'signal'
 ORDER BY c.modified_at_utc DESC;
```

Raise the matching signal with `IJobs.RaiseSignalAsync`, the CLI, or the HTTP signal endpoint.
`value_text` decodes `json` signal values; presence-only, binary, and custom values stay opaque.

### Durable Sleeps And Timers

```sql
SELECT job_id, job_ref, namespace_name, definition_name, checkpoint_name AS timer_name, checkpoint_status, due_at_utc
  FROM acta.checkpoints_view
 WHERE checkpoint_kind = 'timer'
 ORDER BY due_at_utc, job_id;
```

Timers are job-internal checkpoints.
The owning job becomes claimable when the timer is due and consumed.

### Step State

```sql
SELECT job_id, job_ref, namespace_name, definition_name, step_name, step_status, failure_message,
       started_execution_number, recorded_execution_number, result_format, result_text
  FROM acta.steps_view
 WHERE job_id = :job_id
 ORDER BY step_name;
```

An ordinary step is one row, written when it succeeds: `recorded_execution_number` is the execution that recorded it, and `started_execution_number` is null.
When a record sent on its own fails, a second call in that execution checks for a row and stores a start if it finds none.
When a record fails on the body's transaction it rolls back with the writes, so a second call needs no such check.
The row of an at-most-once step, and of a step whose call says `recordStart: true`, is written when the step starts: `started_execution_number` is that execution, and never changes, and `recorded_execution_number` is null while the step is `pending`.
A step's idempotency key is not a column: `IJobs.ListStepsAsync`, `GET /jobs/{jobRef}/steps` and the dashboard report it.

A succeeded step replays from stored result.
A step whose body throws fails the job's attempt and leaves no row, or a `pending` one when the step stores its start, so the job's retry, under its own budget, runs it again; only an at-most-once step ends `failed` or `interrupted`, with the failure on its row.

### Recurring Schedules

```sql
SELECT namespace_name, definition_name, schedule_name, schedule_status, expression, expression_kind, time_zone_id, misfire_strategy, next_occurrence_at_utc, next_evaluation_at_utc, evaluation_status, max_outstanding, outstanding_count, full_behavior, expire_after_seconds, expire_action, availability_calendar_name, start_at_utc, end_before_utc, paused_until_utc, description, pause_message
  FROM acta.schedules_view
 ORDER BY namespace_name, next_occurrence_at_utc NULLS LAST, schedule_name;
```

A schedule whose `expression_kind` is `calendar` names its calendar in `expression`, and one that fires only inside an availability calendar's windows names it in `availability_calendar_name`.
The row keeps the name only; an `evaluation_status` of `failing` on such a schedule is a calendar its `schedule.evaluation-failed` event explains, and the other schedules of the namespace go on ([calendars](./scheduling.md#calendars)).
The catalog itself is `calendars_view`: one row per version with its role, status, and hash.

`start_at_utc` and `end_before_utc` are the schedule's bounds, [start, end) on the occurrences' own instants; null is no bound, and a schedule past its end reads `exhausted` with no `next_occurrence_at_utc` ([finite schedules](./scheduling.md#finite-schedules)).

`expire_after_seconds` and `expire_action` are null together when occurrences never expire; a schedule paused by its expiry carries the pause message `Paused by the expiration policy: an occurrence expired unadmitted.` and `evaluation_status` reads `resumed` between an operator's resume and the admitter's next look.

Each schedule's cursor lives in `schedules_state`, beside its `schedules` row, and the view joins the two.
`next_occurrence_at_utc` is the next instant the schedule is due; an orphaned schedule, and every schedule of a retired definition, has none.
`next_evaluation_at_utc` and `evaluation_status` say when and why the admitter next looks; the permanent job carries no cursor of its own and sits `idle` between firings.
`outstanding_count` is a per-occurrence schedule's roots not yet settled, bounded by `max_outstanding`, and `full_behavior` says whether a due occurrence waits or is skipped at that bound.
Each such root names its schedule in `jobs_view.schedule_id`.

### Per-Occurrence Capacity Drift

```sql
SELECT s.namespace_name, s.definition_name, s.schedule_name, s.evaluation_status, s.outstanding_count, COUNT(j.job_id) AS live_roots
  FROM acta.schedules_view s
  LEFT JOIN acta.jobs_view j ON j.schedule_id = s.schedule_id AND j.job_status NOT IN ('succeeded', 'failed', 'cancelled')
 WHERE s.scheduled_delivery = 'per-occurrence'
 GROUP BY s.namespace_name, s.definition_name, s.schedule_name, s.evaluation_status, s.outstanding_count
HAVING s.outstanding_count <> COUNT(j.job_id)
 ORDER BY s.namespace_name, s.definition_name, s.schedule_name;
```

Every settlement path writes the count in the transaction that settles the root, so this answers no rows unless something wrote around the engine: a manual UPDATE, a partial restore, a bug.
A row whose count sits at `max_outstanding` with fewer live roots is a schedule `waiting-for-capacity` for nothing.
Run it when a schedule looks stuck, not on a timer: it reads every live root of the namespace.
There is no verb that corrects the count; report a row as a defect with its evidence.

### Job Definitions And Effective Policy

```sql
SELECT namespace_name, definition_name, definition_status, input_type_name, input_format_name, result_type_name, result_format_name, job_priority_effective, max_attempts_effective, execution_timeout_seconds_effective, deadline_seconds_effective, retention_seconds_effective, event_recording_effective, alert_profile_effective, alert_channel_name_effective, runbook_url_effective
  FROM acta.definitions_view
 WHERE namespace_name = 'billing'
 ORDER BY definition_name;
```

Use this when a job behaves differently than expected after a deploy or operator override.
Each policy appears three times: the bare column is the default the code declares, `_override` is the operator's edit (`NULL` when none), and `_effective` is the value that runs.
The decoded columns (`job_priority_effective`, `deadline_behavior_effective`, `event_recording_effective`, `alert_profile_effective`) decode the effective value.

### Worker Liveness

```sql
SELECT namespace_name, worker_id, host_name, worker_status, deployment_version, max_concurrent_executors, last_seen_at_utc, expires_at_utc
  FROM acta.workers_view
 ORDER BY last_seen_at_utc DESC;
```

Each heartbeat sets a worker's `expires_at_utc` one lease ahead, by the worker's own `LeaseTtl`.
The workers list reads an Active or Draining worker as stale once that instant has passed, so every host reads the same answer whatever its own heartbeat: it is about when the leases of the worker's jobs lapse, so nothing tells a dead worker from a slow one before then.
Recovery reclaims those jobs on its first pass after the lapse, which can come minutes before the pass that marks the worker Dead, so a recovered job can sit beside its old worker still listed as Active.

Crash recovery marks an Active or Draining worker Dead once its `expires_at_utc` lies further back than the recovering host's `WorkerDeadAfter` less its `LeaseTtl`, about three heartbeats.
Between hosts of one heartbeat that is `JobsOptions.Advanced.WorkerDeadAfter` after the worker's last heartbeat, and the pass never marks a worker Dead while that worker's own lease runs.
A Dead worker that heartbeats again, after a database outage for example, turns Active again.

### Pending Or Failed Alert Delivery

```sql
SELECT alert_id, namespace_name, job_id, job_ref, alert_severity, alert_kind, delivery_status, title, occurrence_count, retry_count, retry_after_utc
  FROM acta.alerts_view
 WHERE delivery_status IN ('pending', 'retrying', 'failed')
 ORDER BY created_at_utc DESC;
```

Alert rows are projections of the event stream or manual handler alerts.
Delivery retries are driven by `sys.alerts`.

### Retention Candidates

```sql
SELECT namespace_name, job_status, COUNT(*) AS jobs_to_purge, MIN(retention_until_utc) AS oldest_retention_until_utc
  FROM acta.jobs_view
 WHERE retention_until_utc IS NOT NULL
   AND retention_until_utc <= now()
 GROUP BY namespace_name, job_status
 ORDER BY jobs_to_purge DESC;
```

`sys.retention` deletes expired terminal jobs and cascading substrate rows.
Three kinds stay and still count here: a stopped permanent job whose definition is live (until the definition is retired), a job that still has children (the tree drains from the leaves), and a finished child whose direct parent or any non-permanent ancestor above it is unfinished or not yet due itself.
Events and alerts age out on `JobsOptions.Retention` ([Retention](#retention)).

### PostgreSQL Vacuum Health

These two read PostgreSQL's own statistics, not Acta's views, and apply to PostgreSQL alone.

```sql
SELECT relname, n_live_tup, n_dead_tup, last_autovacuum, last_autoanalyze,
       pg_size_pretty(pg_total_relation_size(relid)) AS total_size
  FROM pg_stat_user_tables
 WHERE schemaname = 'acta'
 ORDER BY n_dead_tup DESC;
```

`n_dead_tup` is an estimate, so read its course: on a busy `jobs_state` it climbs until autovacuum runs and falls back after.
A count that only climbs while `last_autovacuum` keeps moving means that vacuum runs and does not keep up, most often because something can still see the rows.
`VACUUM (VERBOSE) acta.jobs_state` says which: it reports the rows that are dead but not yet removable.
The second query lists what can hold them:

```sql
SELECT 'session' AS holder, pid::text AS id, usename::text AS role, state, xact_start AS since,
       GREATEST(age(backend_xid), age(backend_xmin)) AS xid_age
  FROM pg_stat_activity
 WHERE (backend_xid IS NOT NULL OR backend_xmin IS NOT NULL) AND datname = current_database() AND pid <> pg_backend_pid()
UNION ALL
SELECT 'standby', pid::text, usename::text, state, NULL, age(backend_xmin)
  FROM pg_stat_replication
 WHERE backend_xmin IS NOT NULL
UNION ALL
SELECT 'replication slot', slot_name::text, NULL, CASE WHEN active THEN 'active' ELSE 'inactive' END, NULL, age(xmin)
  FROM pg_replication_slots
 WHERE xmin IS NOT NULL
UNION ALL
SELECT 'prepared transaction', gid, owner::text, NULL, prepared, age(transaction)
  FROM pg_prepared_xacts
 WHERE database = current_database()
 ORDER BY xid_age DESC
 LIMIT 10;
```

Each row is something that can hold vacuum back, the one that reaches furthest back first, and `xid_age` counts the transactions since.
A session counts by the transaction it has open as much as by the snapshot it reads from, so one left `idle in transaction` after a write is on the list.
Run both as a role in `pg_read_all_stats`, which sees every session.
[Database server settings](#database-server-settings) says what Acta sets on its tables and what to do about a holder.

### Tags

`tags_view` decodes the tagged entity's kind as `entity` while retaining `entity_code` and `entity_id`.
It carries no namespace: join job tags to `jobs_view` for the job's namespace and runtime context:

```sql
SELECT t.entity_id AS job_id, j.job_ref, j.namespace_name, j.definition_name, j.job_status, t.tag_name, t.tag_value
  FROM acta.tags_view t
  JOIN acta.jobs_view j ON j.job_id = t.entity_id
 WHERE t.entity = 'job'
   AND j.namespace_name = 'billing'
   AND t.tag_name = 'tier'
   AND t.tag_value = 'gold';
```

### Quarantined Outbox Rows

These recipes run against the **producer** database's external-outbox table, not the `acta` ledger schema.
The default physical name is `acta_outbox` in the provider's default schema; substitute your configured table/schema.
Status codes are `10` Pending, `20` Claimed, `90` Quarantined.
Only requeue or delete rows the relay has quarantined (`outbox_status_code = 90`); leave Pending and Claimed rows to the relay.
Prefer the audited verbs, `IJobs.Outbox.RequeueAsync` and `DiscardAsync` or `POST /outbox/{jobNamespace}/requeue` and `/discard`, which write `outbox.requeued` and `outbox.discarded` events; these statements leave no audit trail.
Background: [transactional enqueue and the external outbox](./developer-guide.md#relay-behaviour).

Inspect quarantined rows:

```sql
SELECT job_ref, namespace_name, job_name, idempotency_key, failure_count, failure_message, created_at_utc
  FROM acta_outbox
 WHERE outbox_status_code = 90
 ORDER BY created_at_utc;
```

Requeue a quarantined row as the audited requeue does: back to Pending, the failure budget reset, and due now on the database clock.
`failure_message` stays, as the evidence of what quarantined the row, and a quarantined row holds no claim to clear.
Requeue only after fixing the underlying cause (for example deploying the missing job definition), and read [what a requeue does to a lane's order](#an-outbox-row-is-not-reaching-acta) first.

**PostgreSQL**:

```sql
UPDATE acta_outbox
   SET outbox_status_code = 10, failure_count = 0, next_attempt_at_utc = now()
 WHERE outbox_status_code = 90
   AND job_ref = :job_ref;
```

**SQL Server**:

```sql
UPDATE acta_outbox
   SET outbox_status_code = 10, failure_count = 0, next_attempt_at_utc = SYSUTCDATETIME()
 WHERE outbox_status_code = 90
   AND job_ref = @job_ref;
```

**SQLite** (its clock is already UTC):

```sql
UPDATE acta_outbox
   SET outbox_status_code = 10, failure_count = 0, next_attempt_at_utc = strftime('%Y-%m-%d %H:%M:%f', 'now')
 WHERE outbox_status_code = 90
   AND job_ref = :job_ref;
```

Delete a quarantined row that should never be delivered (the payload is wrong and there is no fix):

```sql
DELETE FROM acta_outbox
 WHERE outbox_status_code = 90
   AND job_ref = :job_ref;
```

The `outbox_status_code = 90` guard keeps a requeue or delete from racing a row the relay currently owns: a Claimed row is finalized by token CAS, so a stale operator write against it would not match anyway, but scoping to Quarantined makes the intent explicit and the statement idempotent.

### Describe The Ledger

`display_name` and `description` are the two values of the `ledgers` row an operator may set by hand, with one UPDATE ([Ledger identity](#ledger-identity)).
Acta answers them, in `jobs.Ledger.GetAsync()`, the `ledger` object `jobs deploy --json` prints and the `ledger` of `GET /capabilities`, and compares neither.
They belong in the host's options where a host configures them: a hand edit of either lasts until such a host deploys.
The name is not edited: a ledger keeps the name it was given, and Acta supports no rename.

- Commit the edit at once: on SQL Server with `READ_COMMITTED_SNAPSHOT` off, an open edit holds up every deploy, host start and CLI verb ([known limitations](./known-limitations.md#storage-and-providers)).
- A running host keeps the row it loaded, so it can answer the old text until it restarts.
- A `ledger_name` that breaks the name rule stops every deploy, host start and CLI verb, each failing with a message that names the value, until the row is corrected.

**PostgreSQL and SQL Server** (on SQL Server, write `N'...'` for text beyond ASCII):

```sql
UPDATE acta.ledgers
   SET display_name = 'EMEA production', description = 'Billing for the EMEA entities.';
```

**SQLite**:

```sql
UPDATE acta_ledgers
   SET display_name = 'EMEA production', description = 'Billing for the EMEA entities.';
```

### Identifier Casing In Raw SQL

Names (namespace, job, schedule, signal, channel, lane, tenant, rate meter) are stored lowercase: Acta trims and lowercases them on input.
Keys (idempotency, concurrency, lock, alert deduplication, correlation) are stored as the caller gave them, in any script, case and form included, with surrounding whitespace trimmed.
Names and keys are compared bytewise: on SQL Server their columns carry a binary collation (`Latin1_General_100_BIN2_UTF8`; names are `varchar`, keys `nvarchar`) whatever the database's collation is, and on PostgreSQL and SQLite equality is already exact.
Display text (`display_name`, `alert_message`, `actor`) is stored verbatim and never compared.

For raw SQL this means: compare a name with a lowercase literal, and supply lowercase when you insert a name out of band, since a mixed-case name never matches Acta's equality, uniqueness, or joins; compare a key with the exact text the caller supplied, as an `N'...'` literal on SQL Server, since a plain `'...'` literal takes the database's code page.

```sql
-- finds the tenant regardless of how the caller originally cased the name
SELECT tenant_id, tenant_name, description FROM acta.tenants WHERE tenant_name = 'acme-corp';
```
