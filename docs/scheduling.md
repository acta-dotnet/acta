# Scheduling and calendars

How a `[Schedule]` becomes work, what the admission engine does with the occurrences it finds, where a calendar comes from, and in what order schedules and calendars deploy.
The [developer guide](./developer-guide.md) covers writing the handler the schedule fires, and the [operator guide](./operator-guide.md) the deploy verbs, the control table, and the SQL views.

## The model

Acta represents a scheduled job as one row per named schedule, whose cursor sits in a narrow companion row, plus the work a schedule delivers: a fresh root of kind `occurrence` per admitted occurrence by default (`PerOccurrence`), or one permanent job per definition under opt-in `ScheduledDelivery.Permanent`.
It does not create future job rows for every calendar occurrence.
The schedule cursors move; the admission engine inserts the occurrence's root, or admits a firing onto the `Idle` permanent job, when a cursor is due, and the claim runs it.

The admission engine admits a firing when a schedule is due: on a permanent job, due schedules coalesce into one firing, and `JobContext.TriggeringSchedules` names what fired, each with its occurrence; a per-occurrence schedule admits a root of its own.
A firing retries under `MaxAttempts` like a one-shot, and a spent budget returns the permanent job to `Idle` for its next firing; what a firing that fails for good does to the schedules is the definition's `FiringFailurePolicy`, and what a job verb does to the permanent job is in [trigger, pause, resume, and preview](#trigger-pause-resume-and-preview).

Recurring cadence, missed-time policy, an operator-triggered run, and historical backfill are four different operations.
Keeping them separate prevents duplicate work and makes the schedule cursor understandable in SQL and the dashboard.

| Operation | Changes the recurring cursor? | Creates historical work? | Use it when |
| --- | --- | --- | --- |
| Normal recurring fire | Yes, when the firing is admitted | No | The schedule reaches its next due instant normally. |
| Trigger now | No | No | An operator wants one immediate run without changing cadence. |
| MisfireStrategy reconciliation | Yes | One coalesced catch-up firing (`CatchUpOnce`, `CatchUpLatest`), or every missed occurrence in order (`CatchUpAll`) | The admitter finds a stored occurrence already past: after downtime, a resume, or a timed pause's end. |
| Backfill | Not automatically | Yes, explicitly | The application must process named historical periods as separate business work. |

## Declaring a schedule

```csharp
[Job("reconcile-accounts")]
[Schedule("nightly", "0 2 * * *", TimeZoneId = "Europe/Ljubljana")]
[Schedule("every-5m", "5m", Environments = new[] { "production" })]
public Task Reconcile(JobContext ctx, CancellationToken ct) => ...;
```

- A schedule's name follows the data-name rule (dot-separated `[a-z0-9][a-z0-9_-]*` segments without trailing `-` or `_`, max 128 characters, `sys` and `sys.` reserved), is stable for operators, and is unique within the definition; several `[Schedule]` may decorate one handler, each with its own cursor.
- The expression is a cron with five fields, or six for seconds (for example `"0 * * * *"` or `"*/15 * * * * *"`), an ISO 8601 duration (`"PT5M"`), or a plain one (`"5m"`, `"1h"`).
  The cron token `H`, which some dialects replace with a value picked per job, is not accepted.
  A duration's largest unit is the day: a month or a year has no fixed length, so write it as a cron.
  An interval steps on the grid of its anchor, the deploy that introduced it, and never drifts.
- `TimeZoneId` is `"UTC"` (the default; null or whitespace normalizes to `"UTC"`) or an IANA zone id such as `"Europe/Ljubljana"`.
  Windows ids and `"localtime"` are refused at compile time (`ACTA0124`) and at runtime.
  An interval on its own ignores it; one held to an availability calendar reads the calendar's windows in it.
- On the night the clocks change, a cron that names an hour they skip fires at the moment they jump, one that names an hour they repeat fires once, in its first pass, and a cron that steps through that hour (`*/30 * * * *`) fires in both passes.
- `Environments` names the environments the schedule registers in, matched against `JobsOptions.EnvironmentName` by the deploy; a schedule with no list registers everywhere.
  The attribute expression is compile-time code, so a cadence per environment can be two `[Schedule]` attributes with their own names and `Environments` (`"2s"` for `demo`, `"30s"` for `production`), or read from configuration at startup with `IWorkerBuilder.AddSchedule` below.
- `Description` is persisted on the schedule row, apart from the note an operator writes when pausing or resuming.
- The remaining members are each a section below: `MisfireStrategy`, `ExpireAfter` and `ExpireAction` ([catch-up, misfire, and expiration](#catch-up-misfire-and-expiration)), `MaxOutstanding` and `FullBehavior` ([delivery and capacity](#delivery-and-capacity)), `StartAtUtc` and `EndBeforeUtc` ([finite schedules](#finite-schedules)), and `Calendar` and `Availability` ([calendars](#calendars)).

### Declaring schedules at startup

When a cadence, time zone, or feature flag comes from `IConfiguration` or environment variables instead of a compile-time constant, declare the schedule on `IWorkerBuilder` inside `AddWorker<TManifest>`:

```csharp
builder.Services.AddActa(acta =>
{
    acta.UsePostgres(o => o.ConnectionString = conn);
    acta.AddWorker<BillingJobs>(w =>
    {
        if (config.GetValue<bool>("Schedules:Reconcile:Enabled"))
        {
            w.AddSchedule("reconcile-accounts", "nightly", config["Schedules:Reconcile:Cron"]!, o =>
            {
                o.TimeZoneId = config["Schedules:Reconcile:TimeZone"]; // null falls back to "UTC"
                o.Description = "Nightly account reconciliation";
            });
        }

        // Typed overload resolves the single job in this manifest taking SyncInput,
        // and AddCalendarSchedule binds to a published occurrence calendar.
        w.AddSchedule<SyncInput>("every-5m", "5m", o =>
        {
            o.ExpireAfter = TimeSpan.FromMinutes(10);
            o.ExpireAction = ScheduleExpireAction.Continue;
        });
        w.AddCalendarSchedule("month-end-close", "close", "business-month-end", o =>
        {
            o.TimeZoneId = "Europe/Ljubljana";
            o.Availability = "office-hours";
        });
    });
});
```

- `AddSchedule(jobName, scheduleName, expression, configure)` and `AddCalendarSchedule(jobName, scheduleName, calendarName, configure)` target a job in this worker's manifest by canonical kebab-case name (`scheduleName` takes data-name syntax); `AddSchedule<TInput>(...)` and `AddCalendarSchedule<TInput>(...)` resolve the unique job in this manifest taking `TInput` (and fail fast if zero or multiple jobs match).
- `ScheduleOptions` carries the same settings and defaults as `[Schedule]` (`TimeZoneId = "UTC"`, `MisfireStrategy = CatchUpOnce`, `MaxOutstanding = 1`, `FullBehavior = Wait`, `ExpireAfter` / `ExpireAction`, `Availability`, `StartAtUtc` / `EndBeforeUtc`, `Description`, `Environments`).
- Code-registered schedules merge with `[Schedule]` attributes before catalog validation and obey every rule identically: schedule names must be unique per job across both sources, the target job's input must be zero-input, none-format, or default-constructible (source-generated with zero reflection and full Native AOT support), and omitting a previously registered schedule on a later deploy marks it `Orphaned` until re-added.

### Runtime dynamic schedules

When schedules are owned by application data rather than code (for example, per-customer report cadences, user-configured reminders, or tenant-scoped syncs), create, update, and remove them at runtime through `IJobs.Schedules`, the HTTP API, or the CLI:

```csharp
// Typed AOT-safe upsert: resolves route from SendDigest and serializes the input payload.
await jobs.Schedules.UpsertAsync(
    scheduleName: "acme-daily",
    input: new SendDigest(Channel: "email"),
    expression: "0 9 * * *",
    o =>
    {
        o.TimeZoneId = "Europe/Ljubljana";
        o.TenantName = "acme";
        o.Description = "Acme morning digest";
    },
    ct
);

// Calendar-driven dynamic schedule, or raw ScheduleLookup upsert/remove:
await jobs.Schedules.UpsertCalendarAsync("acme-month-end", new SendDigest("email"), "billing-days", ct: ct);
await jobs.Schedules.RemoveAsync<SendDigest>("acme-daily", reasonMessage: "Customer offboarded", ct: ct);
```

- **Ownership (`ScheduleOrigin`):** Every schedule is either `Declared` (`[Schedule]` or `IWorkerBuilder.AddSchedule`) or `Dynamic` (created via `ISchedules.UpsertAsync`).
  Deploys never modify or orphan `Dynamic` schedules and fail fast if a deploy declares a name that collides with an existing `Dynamic` schedule.
  Runtime `UpsertAsync` and `RemoveAsync` refuse `Declared` schedules (`ControlAction.Rejected`, HTTP `409 Conflict`).
- **Delivery, tenants, and per-schedule inputs:**
  - On `PerOccurrence` definitions, a dynamic schedule may bind a `TenantName` (enforcing `TenantRequirement`, refusing a tenant that does not exist or is `Suspended` when the schedule is written, and holding admission while the tenant is `Suspended` until `ResumeTenant`) and an `Input` payload (omitting `Input` inherits the definition's default input).
  - On `Permanent` definitions, a dynamic schedule takes no per-schedule tenant or input, requires `MaxOutstanding = 1`, forbids definitions with a `Deadline`, and creates the `Idle` permanent slot on demand if none exists yet.
- **Update, retime, and removal:** Updating a dynamic schedule preserves any active pause and retimes the cursor (`schedule.retimed`) only when the timing fingerprint changes.
  `RemoveAsync` hard-deletes the schedule and records `schedule.removed`; in-flight jobs already admitted finish cleanly.
- **Calendar dependent limit:** `PublishCalendar` retimes up to 200 bound schedules per calendar family in one transaction.
  Binding more than 200 schedules (including dynamic per-tenant schedules) to one calendar family blocks publishing new versions of that calendar until schedules are removed, so use cron or interval expressions for large per-tenant fan-outs or partition calendar families.
- **HTTP & CLI:** `PUT /v1/schedules/{jobNamespace}/{jobName}/{scheduleName}` (`201 Created` on insert, `200 OK` on update, `Location` header, `ActaPermissions.Control`), `DELETE /v1/schedules/{jobNamespace}/{jobName}/{scheduleName}?reasonMessage=...`, `GET /v1/schedules?origin=dynamic&tenantName=...`, and `<app> jobs schedule list|get|upsert|remove`.
  In the dashboard, dynamic schedules display an origin badge, tenant link, read-only input payload, and a **Remove** control.

## Normal recurring cursor

Each `[Schedule]` has its own cursor (`next_occurrence_at_utc`), the next undecided occurrence; every earlier one was admitted, skipped, or coalesced, and the `schedule.admitted` and `schedule.skipped` events carry each decision's range.
The admission engine evaluates a schedule when it is due, admits one firing per permanent job per pass, and moves the cursor at admission, not at completion.
A firing is outstanding until its attempt settles: a schedule that comes due meanwhile waits for capacity and is woken by the settlement.
One firing can carry several `JobContext.TriggeringSchedules` when due schedules coalesce; `JobContext.FiringId` names the firing.

Historical executions are visible in the event timeline (`schedule.admitted`, `schedule.skipped`); Acta does not pre-materialize a queue of future occurrences.

Every firing writes its events, work or no work: a job firing every 5 seconds writes `schedule.admitted` and its execution's event each time, some 35,000 rows a day kept for `JobsOptions.Retention` (90 days by default), and a `PerOccurrence` job creates a new job row per firing as well.
A sub-minute schedule usually wants `[Job(EventRecording = EventRecording.Failures, Retention = "1d")]`, which keeps failures, drops routine events, and bounds per-occurrence row growth; a screen that needs a rare event reads it by code, `ListEventsQuery(EventCode: ...)`, rather than from the newest page.
Acta keeps no read of a permanent job's firings; to show them, write a row of your own in the firing's first step, keyed by `ctx.FiringId`.

## Delivery and capacity

`[Job(ScheduledDelivery = ...)]` says how a definition's schedules deliver its work, and it is immutable once deployed: a changed mode fails the deploy, so a new mode takes a new job name.

- `PerOccurrence` (the default): each admitted occurrence is a fresh root job of kind `occurrence` with the definition's default input (serialized at the deploy and stored on the definition, so any host admits it), the schedule as its provenance (`jobs.schedule_id`), its own steps, children, retries, and retention, and an idempotency key of the schedule and the nominal instant, so an occurrence is never admitted twice.
  Three schedules due at one instant make three roots.
- `Permanent`: one permanent job per definition.
  Due schedules coalesce into one firing of it, the handler keeps its durable state across firings, and the permanent job's capacity is one outstanding firing.

| Mode | What a firing runs | Best for |
| --- | --- | --- |
| `PerOccurrence` (the default) | A fresh root per occurrence (kind `occurrence`), with its own state, retries, result, and retention | Work where each period or event is distinct: a billing run, an import, a notification |
| `Permanent` | The one permanent job, `Idle` between firings; its steps, variables, and progress persist across firings, and the handler may reset them as its final action | Synchronization, reconciliation, incremental controllers, repeated maintenance |

```csharp
[Job("import-files")]                                                        // PerOccurrence (default): a fresh root per occurrence
[Schedule("hourly", "PT1H", MaxOutstanding = 1)]
public Task Import(ImportFiles input, JobContext ctx, CancellationToken ct) => ...;

[Job("sync-orders", ScheduledDelivery = ScheduledDelivery.Permanent, EventRecording = EventRecording.Failures)]
[Schedule("every-5s", "PT5S")]
public Task Sync(JobContext ctx, CancellationToken ct) => ...;
```

Both modes run through the same admission and execution engine, and a definition without schedules is an ordinary definition: no permanent job is created for it.

A scan that runs more often than once a minute, and mostly finds nothing to do, belongs on a `Permanent` job with `EventRecording.Failures`: a firing that succeeds updates the job's own rows and inserts none beside what its handler stores, after the job's first firing and unless the one before it failed.
A per-occurrence firing inserts a job of its own, whose rows stay until its `Retention` has passed, and at `EventRecording.Audit`, the default, a firing of either mode inserts its events as well.

Backfilling historical periods is application work under either mode ([backfill](#backfill)).
The [continuous-synchronization lab](../learn/100-scheduling/109-continuous-synchronization/) runs the permanent mode through a real worker crash and prints the rows.

`[Schedule(MaxOutstanding = 1, FullBehavior = ScheduleFullBehavior.Wait)]` bounds a per-occurrence schedule's unsettled roots: queued, executing, retrying, paused, and suspended roots all count, children and ordinary enqueues do not, and a manual trigger counts like an occurrence.
Every terminalization releases the charge once (a completion, a cancel, a reclaim that spends the budget, a retire): the count is the roots whose firing is still pending, so only the settlement that ends a root's firing releases it.
A restart of a finished root takes the charge again and is Rejected when the schedule is full or gone, and a root that lands `Failed` is a firing that failed for good under `FiringFailurePolicy`.
At the limit, `Wait` leaves the occurrence undecided and parks the schedule until a settlement wakes it, when the misfire policy decides the backlog; `Skip` passes over the occurrence with the audited reason `capacity` (`schedule.skipped`) and advances.
An opt-in `Permanent` definition's schedules allow only 1 (`ACTA0125`).

A per-occurrence schedule's decisions that make no root, a skip or an ended pause, are audited against the definition; an admission or a manual trigger is audited against the root.
The [per-occurrence-delivery how-to](../learn/100-scheduling/110-per-occurrence-delivery/) runs one at a limit of two, skipping what arrives while it is full.
A `PerOccurrence` definition declares no lane.
Its deadline counts from each root's admission, not from its occurrence, so a root admitted late under catch-up or `FullBehavior = Wait` starts its clock late.

## Trigger now

`IJobs.Schedules.TriggerAsync(...)` admits a manual firing, due now: on a `Permanent` definition onto the permanent job, on a `PerOccurrence` definition as a fresh root charged to the schedule.
It leaves the selected schedule's own cursor and cadence untouched.
`<app> jobs schedule trigger <ns>/<job>/<name>` does the same from the command line and prints the ref of the job it made ready.

Use it for:

- rerunning a report against current state;
- validating a repaired dependency immediately;
- asking a controller to scan for work now.

Do not use it to represent "run the 2026-06-01 occurrence."
A trigger-now execution has no historical period identity unless the job input or application data supplies one.

The dashboard confirmation records an optional note.
Triggering is rejected when the schedule is paused, when its permanent job is not `Idle` (paused, cancelled, failed, or with a firing outstanding), or when a per-occurrence schedule is at `MaxOutstanding`; a missing or orphaned schedule is not found.
A trigger is not deduplicated: a retry after a lost response admits a second job on a per-occurrence schedule, while a permanent job rejects it until it is `Idle` again.

## Catch-up, misfire, and expiration

`MisfireStrategy` decides what a schedule does with the occurrences it finds already past when it is evaluated:

| Strategy | The missed occurrences | What fires |
| --- | --- | --- |
| `CatchUpOnce` (default) | Coalesced into one firing: the earliest is the nominal occurrence, the latest its `CoveredThroughUtc` | One, at once |
| `Skip` | Skipped (`schedule.skipped`), except the latest when it is within the grace, a fixed minute | The latest, on time only |
| `CatchUpLatest` | Coalesced into the latest; the earlier ones are audited as skipped | The latest, however late it is |
| `CatchUpAll` | Kept | Each in order, one per settlement, within the schedule's capacity |

Under `CatchUpAll` the schedule is due again the moment a firing is admitted: a permanent job parks until that firing settles and takes the next occurrence then, and a per-occurrence schedule admits one root per pass up to `MaxOutstanding`, then waits or skips by its `FullBehavior`.
Ten missed hourly occurrences are one run under `CatchUpOnce` or `CatchUpLatest`, one run under `Skip` only if the tenth is still within the grace, and ten runs under `CatchUpAll`.
A schedule that names no strategy catches up once, so a run the application expects is not lost to a restart.
Where a late run is worse than none, a morning mail for one, name `Skip`, or bound how late a run may be with `ExpireAfter` and `ExpireAction`.

The admission engine applies the strategy whenever it evaluates a stored occurrence that is already past: after downtime, when a paused schedule resumes, and when a timed pause ends.
An occurrence less than a minute overdue still counts as due.
A deploy never decides an occurrence: it registers the declaration and leaves the decision to the running fleet, so a deploy with an unchanged schedule changes nothing, and a worker start writes no schedule at all.
A changed expression, expression kind, time-zone id, interval anchor, availability calendar name, or bound retimes the schedule at the deploy: the old timing's undecided occurrences are discarded (`schedule.retimed`) and the cursor seeds from the new timing's first occurrence after now.
The zone counts by its declared id, not by the rules a host's time-zone data gives it, so a deploy from a host with other time-zone data retimes nothing ([known limitations](./known-limitations.md#execution-model)).
A timed pause decides as of its end: an occurrence inside the window is skipped under `Skip`, runs once under `CatchUpOnce`, runs as the latest under `CatchUpLatest`, and runs in order under `CatchUpAll`.
The skip does not wait for capacity: a pause that ends behind a busy permanent job or a full schedule skips its window then, so nothing from inside it fires when the job frees.

`[Schedule(ExpireAfter = "1h", ExpireAction = ScheduleExpireAction.Continue)]` bounds how old an occurrence may be when it is evaluated.
Occurrences older than the age are decided first and without work, audited as `schedule.skipped` with the reason `expired`, and the strategy then decides the rest.
`Continue` moves on.
`Pause` also pauses the schedule, with the pause message `Paused by the expiration policy: an occurrence expired unadmitted.` and a `schedule.paused` event with the reason `expired`, so an operator learns that the schedule fell behind.
The first evaluation after an operator's resume (`evaluation_status` is `resumed` until then) and the end of a timed pause expire the stale part of the backlog without pausing again, so a resumed schedule moves on.
Expiration does not wait for capacity: an evaluation expires every occurrence past the age before it asks whether the permanent job or the schedule can take one, so a schedule parked behind a busy permanent job or a full schedule discards its stale backlog at its next evaluation (under `Continue` that is the settlement that frees it, since only `Pause` wakes a parked schedule at the expiry), and one parked under `Pause` wakes when its waiting occurrence ages past the expiry, so it pauses then.
A deploy that changes a parked schedule's expiry, or its capacity, wakes it for the next pass, so an expiry added while the schedule is stuck applies without waiting for a settlement; the cursor and an operator's pause are left as they are.
Without an expiry, `CatchUpAll` runs the whole backlog.

What the admitter does, by what it finds:

| It finds | `Skip` | `CatchUpOnce` | `CatchUpLatest` | `CatchUpAll` |
| --- | --- | --- | --- | --- |
| A worker start after a deploy | Nothing is decided at start; the first pass decides as after downtime | same | same | same |
| Downtime: n occurrences passed | The latest fires if within the grace, else all are skipped | One firing covering all n | The latest fires, n-1 skipped | n firings, in order |
| An indefinite pause resumed | As downtime | As downtime | As downtime | As downtime: the backlog runs |
| A timed pause ended | The window's occurrences are skipped; one at its end fires | One firing for the window | The latest fires | In order |
| A busy permanent job or a full schedule | Parks as `waiting-for-capacity`; decides as above when the settlement wakes it, or under `Pause` when the waiting occurrence expires | same | same | Parks between firings |
| Occurrences older than `ExpireAfter` | Expired first, with the reason; `Pause` then pauses the schedule | same | same | same |

## Finite schedules

`StartAtUtc` and `EndBeforeUtc` bound a schedule to the occurrences in [start, end), each a UTC instant written with a `Z`; either may be left out, and a start must be earlier than an end (`ACTA0129`).

```csharp
[Job("year-end-push")]
[Schedule("hourly", "0 * * * *", StartAtUtc = "2027-12-01T00:00:00Z", EndBeforeUtc = "2028-01-01T00:00:00Z")]
public Task Push(JobContext ctx, CancellationToken ct) => ...;
```

The bounds are on the occurrences' own instants, not on when they run: the first occurrence is the first the expression produces at or after the start, an interval with a start steps on the start's grid (`start + k * interval`), and the last is the last before the end.
An occurrence before the end that is evaluated after it is decided by the misfire and expiry policies exactly as any late occurrence, so a `CatchUpAll` schedule finishes its backlog after the end and a `Skip` schedule skips it.
Past the end the schedule reads `exhausted` with no next occurrence, as a calendar with no instant left does; no event marks it.
Extending the end in a later build is a timing change: the schedule retimes and goes on.
So is declaring a bound on a running schedule, which discards its undecided occurrences as any retime does.
A trigger fires the schedule whatever its bounds.
`schedules_view` shows the bounds as `start_at_utc` and `end_before_utc`, and the schedule read as `startAtUtc` and `endBeforeUtc`.

## Calendars

A schedule's occurrences come from a cron, an interval, or a calendar: something that answers "the first occurrence after this instant".
A settlement calendar, a payroll calendar, or a list of release dates is such a calendar.
An availability calendar is the other role: it says when a schedule may fire at all (office hours, the complement of a maintenance blackout), and it filters any source.
A schedule names a calendar family by `Calendar`, by `Availability`, or by both, and the family lives in the calendar catalog: `IJobs.Calendars`, the `/calendars` routes of the HTTP API, the dashboard's calendar pages, and `calendars_view`.

```csharp
[Job("settle")]
[Schedule("month-end", Calendar = "settlement-days", TimeZoneId = "Europe/Ljubljana")]
public Task Settle(JobContext ctx, CancellationToken ct) => ...;

[Job("sync-crm")]
[Schedule("quarter-hourly", "*/15 * * * *", Availability = "office-hours", TimeZoneId = "Europe/Ljubljana")]
public Task Sync(JobContext ctx, CancellationToken ct) => ...;
```

A deploy step saves, previews, and publishes the families those schedules name, each from its file:

```csharp
var officeHours = new CalendarLookup("sys", "office-hours");
var draft = await calendars.SaveDraftAsync(officeHours, CalendarRole.Availability, await File.ReadAllTextAsync("calendars/office-hours.json"));
var preview = await calendars.PreviewAsync(officeHours, draft.Version!.Value, timeZoneId: "Europe/Ljubljana");
await calendars.PublishAsync(officeHours, draft.Version.Value);
```

`calendars/office-hours.json`:

```json
{
  "kind": "weekly-availability",
  "timeZone": "schedule",
  "weekly": [{ "days": ["Monday", "Tuesday", "Wednesday", "Thursday", "Friday"], "windows": [["09:00", "12:00"], ["13:00", "17:00"]] }],
  "dateOverrides": { "2027-12-24": [["09:00", "12:00"]], "2027-12-25": [] },
  "excludedRanges": [{ "from": "2027-08-01", "to": "2027-08-14" }]
}
```

The step runs again as it is: a file nobody changed saves nothing, and its version, already current, publishes nothing.

- A family is a name in a namespace, or in `sys`, the shared scope every namespace binds; a name belongs to one scope.
  A schedule's calendar name resolves to the namespace's family of that name, else to the shared one in `sys`.
- Each save of a changed definition is a new immutable version, and the one Published version is what the name resolves to, read afresh at every evaluation and every preview.
  The schedule row stores the name and nothing about the version it resolved to, and the timing fingerprint covers the name only, so a deploy never retimes a schedule over its calendar; a publication does, as below.
- A definition is JSON with a `kind`, and every problem in one is reported with its JSON path.
  The kinds:

| Kind | Role | Members |
| --- | --- | --- |
| `weekly-availability` | Availability | `weekly` rules of `days` and local `windows`, each bound `HH:mm` or `HH:mm:ss`, an overnight window ending on the next date; `dateOverrides` replacing one date's windows, or closing it with `[]`; `excludedRanges` subtracted last, each a pair of dates `from` and `to` or a pair of instants `fromUtc` and `toUtc` in UTC with a `Z` |
| `intersection` | Availability | `of`: inline availability definitions |
| `subtraction` | Availability | `from` and `minus`: inline availability definitions |
| `explicit-instants` | Occurrence | `instants`: UTC instants (`2027-01-15T16:00:00Z`) or local date-times (`2027-01-15T16:00`) |
| `daily-local-time` | Occurrence | `times` on `days` (every day when absent), minus `excludedDates` |
| `business-day` | Occurrence | the `nth` (1 when absent) `first` or `last` business day (`select`) of each `week`, `month`, `quarter`, or `year` (`period`), over `businessDays` (Monday to Friday when absent) minus `holidays`, at a local `time` |
| `at-opening` | Occurrence | `availability`: an inline availability definition, each of whose window starts is an occurrence |
| `union` | Either | `of`: inline definitions of the calendar's role |

- The `settlement-days` family above could be `{"kind":"business-day","select":"last","period":"month","time":"16:00"}`: the last weekday of each month at 16:00 in the schedule's zone.
- `timeZone`, on the kinds that read local times, is `"schedule"` (or left out, for the schedule's zone), `"UTC"`, or an IANA zone id such as `Europe/Ljubljana` that the host knows (Windows ids and `"localtime"` are refused; `[Schedule]`'s `TimeZoneId` enforces the same IANA-or-UTC rule).
  A kind that combines other definitions takes none, since each operand names its own.
- A local time in a DST gap resolves to the instant time resumes; an ambiguous one to its earlier instant.
- A rule the kinds cannot express is a cron, an interval, or a list of `explicit-instants` that a job or a deploy step generates and publishes.
- The format is calendar definition version 1, and its meaning is fixed for every 1.x release: a definition a 1.0 build takes hashes to the same bytes and computes the same calendar in each later one.
  The language grows only by new kinds and new optional members; every v1 object is closed and a build that does not know a member refuses it by path, never reads it as something else.
  A later breaking format version requires an explicit new root member; `"$schema"` is an editor aid only and is never a version switch.
- A JSON Schema of the format is published at `https://useacta.net/schemas/calendar-definition-v1.json`, the file [calendar-definition.schema.json](./reference/calendar-definition.schema.json).
  A definition kept in a file may name it in a root `"$schema"` member, so an editor checks and completes the file; the member is read and not stored, so it changes no hash and makes no version.
  The HTTP draft takes it the same way: the OpenAPI document types the draft's `definition` as `CalendarDefinitionDocument`, a definition whose root may hold the member, and a read answers the stored definition as `CalendarDefinition` without it (leaving response schemas open for forward compatibility).
  Weekdays are exact English names `Monday` to `Sunday`, case-sensitive.
  The schema checks shape; the rules beyond shape stay with the server, which answers them by path: the kind belongs to the family's role, a window's end differs from its start (an end before the start is on the next date, and `24:00` is the end of the day), a date range ends on or after its first date, an instant range ends after it starts, every date and instant exists, the host knows the zone, `nth` is reachable in the period for the listed business weekdays, no member name repeats, no text holds half of a UTF-16 surrogate pair, and a definition holds at most 64 KB as sent and as stored, 16 levels of JSON, and 5000 list items in all.
- Every window is `[start, end)`: the start is open time and the end is not, so windows that touch join into one and a firing exactly at an opening counts while one exactly at a close does not.
  That holds for a weekly window, an excluded range of instants, and the windows a preview answers, which are in UTC and open-ended when the end is null.
  An excluded range of dates covers both of its dates whole.
- An occurrence outside every window is omitted, never shifted: an interval tick in a closed window is dropped and the next tick inside an open one fires on the grid; a cron tick or a calendar instant likewise.
  An availability calendar opens no time the source does not produce.
- Exhaustion is null: a calendar with no instant left, or an availability calendar with no open time left, leaves the schedule `exhausted`.
  Everything else is an error, never exhaustion: a name with no published version, a version this build cannot read, or a calendar that throws, such as a weekly availability whose exclusions close it for good.
  The schedule then reads `failing`, a `schedule.evaluation-failed` event records the reason once, at every recording level, the worker logs it once, and the admitter retries after a minute.
- A `union` passes over a part that is closed for good and answers from the rest; with every part closed it is closed as its first part is.
  A `subtraction` whose `minus` is closed for good cuts nothing.
  A `subtraction` or `intersection` that leaves nothing open within 1,100 days is closed for good too, and says so.
- A preview of a schedule whose calendar has no published version throws `CalendarUnavailableException`, naming the calendar; over HTTP it is a 409 problem whose detail names it.

The workflow keeps a calendar's definition beside the code that names it:

1. Keep each definition's JSON in source control.
2. Save it as a draft: `SaveDraftAsync`, `POST /calendars/{jobNamespace}/{calendarName}/drafts`, or the dashboard.
3. Preview the draft beside the current version: `PreviewAsync`, `GET /calendars/{jobNamespace}/{calendarName}/preview`, or the dashboard.
4. Publish it, with `PublishAsync`, `POST /calendars/{jobNamespace}/{calendarName}/publish`, or the dashboard, before the deploy of the jobs that name it.

- Workers never publish.
  A deploy checks every calendar its schedules name before it writes anything, and one that finds a calendar not ready fails, writing nothing, and lists each schedule as `namespace/job/schedule` with its calendar and the reason: no published version, a version published under the other role, or a version this build cannot read, with the compiler's problem.
- `GetAsync` answers a family's head with one version's `Definition`, the stored JSON text, which a draft takes back as it is.
- Every verb's expected version is optional, and leaving it out skips the check.
  A caller that edits what it read passes the version it read (`expectedLatestVersion`, `expectedCurrentVersion`), so a change made in between is a `VersionConflict` rather than an overwrite.
- `SaveDraftAsync` saves the definition as the family's latest version plus one and creates a namespace no worker has run in yet.
- A save of the definition the latest version already holds writes nothing and answers `AlreadyInState` with that version, whatever the expected version; the comparison is of the JSON's content, so layout and whitespace do not count.
- A save of the definition an Archived latest version holds saves a new draft, which revives the family.
- A definition that does not compile throws `CalendarDefinitionException`, whose message and `Problems` list every problem with its JSON path, and writes nothing; over HTTP the draft answers 409 `rejected` with the same `problems`.
- A role other than the family's, or a name the other scope holds, answers `Rejected` with the reason.
- `PreviewAsync` forecasts a version beside the current one and lists up to 100 bound schedules with an overdue flag, overdue ones first, with `SchedulesTotal` and `OverdueTotal` counting them all; `ListDependentsAsync` pages every one.
- `PublishAsync` makes a draft current and retimes every schedule that names the family in its scope, in one transaction: each cursor seeds from the new version's first occurrence after now, and `schedule.retimed` is recorded.
  A paused schedule is retimed and stays paused, and an orphaned one is left as it is.
  A family that more than 200 schedules bind is refused.
- Publishing the version already current answers `AlreadyInState` and changes nothing: no schedule is retimed, no event is recorded, and an overdue occurrence does not refuse it.
  Two publications of one draft at once publish it once, and the second answers `AlreadyInState`.
- A schedule holding an undecided overdue occurrence refuses the publication (`OverdueDecision.Refuse`, the default) until it is drained; under `OverdueDecision.Skip` the occurrence is audited as `schedule.skipped` with the reason `retimed`.
- `ArchiveAsync` retires the current version of a family no live schedule names.

## Backfill

Acta currently has no dedicated schedule-backfill API.
Backfill is application work and should be materialized explicitly with a period in the input, an idempotency key, and usually a correlation id or tags for operator search.

```csharp
public sealed record ReconcileDay(DateOnly Day);

foreach (var day in requestedDays)
{
    await jobs.EnqueueAsync(
        new ReconcileDay(day),
        o => o
            .IdempotencyKey(
                ActaKey.From("reconcile-day", day))
            .CorrelationKey($"backfill:{requestId}"),
        ct);
}
```

This makes each historical period visible, retryable, and deduplicated.
The recurring controller row keeps its normal cadence while backfill jobs carry the historical identity.

Before a large backfill:

- estimate downstream load and database write volume;
- choose a distinct correlation key and tags;
- use deterministic idempotency keys per historical period;
- decide whether normal recurring work should remain active;
- verify retention is long enough for the incident/audit window;
- start with a small range and inspect the dashboard timeline and alerts.

## Trigger, pause, resume, and preview

Address a schedule by its path: the namespace, the scheduled job's name, and the schedule's name.
The permanent job carries no idempotency key; `GET /schedules` and the dashboard carry its ref.
A schedule of a `PerOccurrence` definition has no permanent job: trigger-now admits a fresh root charged to the schedule, and is rejected while the schedule is at `MaxOutstanding`.
An applied trigger answers the job it made ready as `jobRef`, the permanent job or the fresh root.
`GET /schedules/{jobNamespace}/{jobName}/{scheduleName}` reads the schedule a path names, in any status, with the members its `GET /schedules` row carries, and answers 404 when the path names none (`ISchedules.GetAsync` in code).

```csharp
var nightly = new ScheduleLookup("billing", "reconcile-accounts", "nightly");

await jobs.Schedules.TriggerAsync(nightly, reasonMessage: "validate repaired upstream");
await jobs.Schedules.PauseAsync(nightly, untilUtc: maintenanceEndsUtc, reasonMessage: "maintenance");
await jobs.Schedules.ResumeAsync(nightly, reasonMessage: "maintenance complete");
```

- Pausing a schedule takes it out of admission without moving its cursor.
  An indefinite pause needs a resume; a timed pause ends by itself, and the admitter applies the misfire policy as of its end.
- A pause that changes nothing, of a schedule already paused until the same instant, and a resume of a schedule that is not paused answer `AlreadyInState` and record no event.
  A pause with another end moves the pause and is recorded.
- Pausing the permanent job (`IJobs.PauseAsync`) stops all its schedules until an operator resumes, restarts, or cancels it; worker restarts and deploys leave it paused, and trigger-now is rejected.
- A permanent job whose schedules are all paused or removed sits `Idle` with nothing due until a schedule offers a run.
- `await jobs.RescheduleAsync(JobLookup.Permanent("shop", "nightly-sync"))` runs a permanent job now by its definition's name, and every `IJobs` call that takes a job takes that lookup.
- Rescheduling a permanent job (`IJobs.RescheduleAsync`, the dashboard's Run now, or `POST /jobs/{jobRef}/reschedule` with no instant) runs it now: an `Idle` one, or a Paused one with no firing outstanding, takes a manual firing at the instant, the same firing a schedule trigger admits and rejected the same way in a suspended namespace, and returns to `Idle` when it settles; one mid-firing keeps its firing and moves its instant.
- Enqueueing a permanent job's definition (`jobs.EnqueueAsync(new SyncOrders { Since = yesterday })`) does not fire the permanent job: it creates an ordinary job beside it.
  That job runs as any enqueued job does, with the input given, with no triggering schedule and no `ctx.FiringId`, and with a retry budget and variables of its own, so it reads none of the permanent job's variables.
  The permanent job, its schedules and its state are untouched, and the two may run at the same time; the definition's concurrency limit and rate count both, so under a limit of one they take turns.
  Use it for a one-off run with its own input, and reschedule the permanent job itself to take a firing now.
- Cancelling a permanent job ends it until a restart.
  Retention keeps it while its definition is live ([retention](./operator-guide.md#retention)); once the definition is retired and retention has deleted the job, a deploy that declares the definition again registers a new permanent job.
- `[Job(FiringFailurePolicy = ...)]` decides what a firing that fails for good does to the schedule: `Continue` (the default) leaves it scheduled, so the next occurrence fires; `Pause` pauses with the pause message `Paused by the firing failure policy: the last firing failed for good.`, each resumable on its own.
  On a `PerOccurrence` definition, `Pause` pauses only the failing firing's own schedule (leaving sibling schedules, including other tenants' dynamic schedules on the same definition, active); on a `Permanent` definition, `Pause` pauses every active schedule on that permanent job.
  A completion that spends the budget and a reclaim that does apply it alike, as does a per-occurrence root that lands `Failed`; a handler's own fail or cancel stops a permanent job instead.
  A retired definition's schedules are left alone, so a firing that fails after the retire does not hold them paused through a redeploy.
  The pause is recorded as `schedule.paused` at every recording level.
- A permanent job has no idempotency key: an ordinary job keyed by the job name is unrelated to it, so a permanent job is found by its ref, or by its definition's name with `JobLookup.Permanent("shop", "nightly-sync")`, never by a key; `GET /schedules` and `ISchedules.ListAsync` carry the permanent job's ref.
  A per-occurrence root's key is `sys.occurrence.{hash}.{instant}`, where `{hash}` stands for the job and schedule names and `{instant}` is the occurrence in UTC (`2026-11-26T02:00:00.0000000Z`), and a manually triggered one's `sys.manual.{firing}`, its firing's id; neither holds a database id.
  The exact forms are in [architecture decisions](./architecture-decisions.md#storage-and-naming).
- Preview computes upcoming instants without touching the cursor, and is safe on a paused schedule.
  It counts from now; in code `jobs.Schedules.PreviewFromAsync(nightly, fromUtc, count: 5)` answers the occurrences after an instant you give, such as the end of a maintenance window.
  `<app> jobs schedule preview <ns>/<job>/<name> [--from <instant>] [--count <n>]` prints them from the command line, in the schedule's time zone and in UTC.
- A `Declared` schedule's expression and time zone are code-owned: a deploy changes them, and an operator pauses, resumes, or triggers.
  A `Dynamic` schedule is updated or removed at runtime via `ISchedules.UpsertAsync` / `RemoveAsync`, HTTP `PUT` / `DELETE`, or `jobs schedule upsert` / `remove`.
  An unchanged upsert returns `AlreadyInState` without bumping the version or recording `schedule.upserted`.
  Removing a dynamic schedule deletes that schedule identity while already-admitted runs finish independently; those runs do not count toward `MaxOutstanding` if a new schedule is later created with the same name.
  The version moves with applied schedule changes and deploys, not with each fire.

A schedule has no events route of its own.
A permanent schedule's events are its permanent job's: read them at `GET /jobs/{jobRef}/events` with the schedule's `jobRef`.
A per-occurrence schedule records its admissions and manual firings on the root each one enqueued, and its other events on its definition.
`GET /definitions/{jobNamespace}/{jobName}/events` lists every schedule event of the definition, of either kind, and each event names its schedule in the `schedule` member of its details.

What each job verb does to a permanent job from each status is in the operator guide's [verb table](./operator-guide.md#what-each-verb-does-from-each-status).

## Deploying schedules and calendars

- `<app> jobs deploy` and `<app> jobs migrate` write the definitions and schedules this build declares and record its version; a worker start writes none of them ([deploying jobs](./operator-guide.md#deploying-jobs)).
  Under `MigrateOnStartup` a start does the deploy, in a namespace neither verb has deployed.
- A deploy with an unchanged schedule changes nothing.
  A changed expression, expression kind, time-zone id, interval anchor, availability calendar name, or bound retimes the schedule and discards its undecided occurrences; the zone's rules are not compared, only its id.
  No deploy decides an occurrence, the running fleet does ([catch-up, misfire, and expiration](#catch-up-misfire-and-expiration)).
- The calendars a deploy's schedules name are published before it ([calendars](#calendars)).
  A publication and a deploy that binds its family never interleave: whichever starts second waits, so the deploy reads the version the publication leaves, or the publication retimes the schedules the deploy wrote.
- A schedule a deploy drops is orphaned, recorded as `schedule.orphaned`, and comes back without its pause when a build that declares it deploys, recorded as `schedule.retimed`; both are written at every recording level.
  To hold a permanent job across a rollback, pause the job, not the schedule.

## Reading schedules in SQL

`schedules_view` joins each schedule to its cursor, and `calendars_view` lists every calendar version with its role and status; the operator guide's [recurring schedules](./operator-guide.md#recurring-schedules) and [per-occurrence capacity drift](./operator-guide.md#per-occurrence-capacity-drift) recipes read them.

## Testing and how-tos

A test fires a schedule without an admitter loop with `ForceScheduleDueAsync` and `AdmitOnceAsync` ([testing a scheduled job](./developer-guide.md#testing-a-scheduled-job)).

How-tos [`103-multiple-schedules`](../learn/100-scheduling/103-multiple-schedules/), [`105-schedule-control`](../learn/100-scheduling/105-schedule-control/), [`106-schedule-misfire`](../learn/100-scheduling/106-schedule-misfire/), [`108-calendar-catalog`](../learn/100-scheduling/108-calendar-catalog/), [`112-office-hours`](../learn/100-scheduling/112-office-hours/), [`113-business-day-schedule`](../learn/100-scheduling/113-business-day-schedule/), [`114-holiday-calendar`](../learn/100-scheduling/114-holiday-calendar/), [`110-per-occurrence-delivery`](../learn/100-scheduling/110-per-occurrence-delivery/), and [`111-firing-failure-policy`](../learn/100-scheduling/111-firing-failure-policy/) show each behavior.
