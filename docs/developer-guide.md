# Developer guide

How to write, configure, and test Acta jobs: the model and its vocabulary, the handler contract, configuration, transactional enqueue and the outbox, schedules, contract evolution, and testing.
Running Acta in production is the [operator guide](./operator-guide.md).

## Concepts and glossary

Acta is SQL-native durable work for .NET.
It records jobs, retries, schedules, checkpoints, events, workers, and operator controls in your database.

Durable work lives in SQL: the durable record of background work is kept as rows you can `SELECT`.
There is no broker required, no sidecar, no hosted control plane, and no deterministic replay engine.

This is the single conceptual on-ramp for Acta: the vocabulary to hold before reading the handler contract, operator guide, or generated references.
It is descriptive.
The source-owned API docs in `src/Acta` are authoritative for exact signatures and contracts.

For the rationale behind these choices (why one table, why leaderless, why checkpoints over replay), see [architecture decisions](./architecture-decisions.md).

### Glossary

| Term | Meaning |
| --- | --- |
| **Job** | The only independently claimable work unit. One identity/input row in the `jobs` table plus its 1:1 live-state row in `jobs_state`. One-shot work, delayed work, permanent jobs, coordinating parents, child jobs, and system maintenance all use the same tables. |
| **Execution** | One recorded run of a handler. At the default recording level every run is recorded as one outcome event on `(JobId, ExecutionNumber)` (succeeded, failed, orphaned, yielded, or terminally failed), carrying the worker, the handler's duration, and how long the run sat due before a worker claimed it (`WaitMs`); the `Failures` level records less. A run in progress is its `jobs_state` row. |
| **Attempt** | One try at the work that counts against retry policy when it fails. `MaxAttempts` is the job's retry budget, and a step retries through it: a step body that throws fails the attempt. Successful executions are recorded but do not consume the budget. |
| **Status** | The lifecycle-or-outcome code on every entity that has one, named for its table (`jobs_state.job_status_code`, `workers.worker_status_code`, `steps.step_status_code`, `checkpoints.checkpoint_status_code`, ...). The job's `jobs_state` row stores current status; events explain transitions. |
| **Firing** | One admitted occurrence of a `[Schedule]`, or the occurrences of several schedules due at once coalesced into one, with an envelope naming the contributors: on a permanent job the `sys.firing` checkpoint, on a per-occurrence definition a fresh root. 1:1 with an execution in steady state; the misfire policy decides what happens to occurrences nobody admitted in time. |
| **Namespace** | The service-owned execution boundary. A worker claims only jobs in its own namespace, and only its recovery pass reclaims their expired leases. One `AddWorker(...)` owns one namespace; a process can host several. A project declares its namespace once, with `[assembly: JobNamespace(...)]`, and a class may declare its own, `[JobNamespace(...)]`, so one project can hold several namespaces. The name is permanent: jobs, schedules and keys are stored under it and there is no rename, so name it for the work the service owns, never for an environment or a version. |
| **Lane** | An ordered sequence of jobs within a namespace, named at enqueue or on the definition. A lane runs one job at a time, in enqueue order, and the jobs behind its head wait as `Blocked`. See [Lanes](#lanes). |
| **Tenant** | Optional, validated scope naming the customer / business entity a job is *about*. Registered in the Acta-owned `tenants` catalog by a `TenantName`, a data name (`[a-z0-9][a-z0-9_-]*` segments joined by `.`, without trailing `-` or `_`) such as `acme-corp` or `customer_42` and resolved to `jobs.tenant_id` at enqueue. Audit / query / runtime scope only, not an ownership, claim, or scheduling boundary. |
| **Provider** | The durable SQL backend. SQL Server and Postgres are the distributed providers; SQLite is the embedded single-node provider used by how-tos, demos, tests, and local exploration. |

### One durable work unit

A **Job** is the only independently claimable work unit: what a worker claims under a lease, retries under a budget, and the event history audits.
Its stored kind says only whether it is an ordinary job, a scheduled definition's permanent job, or the root a schedule created for one occurrence; everything else about its shape comes from the descriptor and the row.

Everything is a job.
A background task is a job.
A recurring synchronization controller is a job: one permanent job the schedule fires again and again, `Idle` between firings, keeping its durable state across them.
A parent coordinating work is a job, and its children are ordinary jobs that carry their lineage.
A job waiting days for a signal or a timer is still one job, holding a row and no worker.
Steps, variables, timers, signals, and checkpoints are not jobs: they are durable state that belongs to a job and shares its claim, lease, retry budget, and event history, never claimed on their own.
A workflow is a composition of these, not a second execution engine: the same claim, lease, recovery, and operator controls serve all of it, which is why there is no separate workflow runtime and nothing new to operate.
Under per-occurrence delivery each scheduled occurrence is a root job of its own, of kind `occurrence` ([delivery and capacity](./scheduling.md#delivery-and-capacity)); the [continuous-synchronization lab](../learn/100-scheduling/109-continuous-synchronization/) runs a permanent job through a real worker crash.

### Three identities

- `JobId`: the internal numeric id, for joins and SQL debugging.
  A job's own JSON never carries it; an event names its subject by it (`entityId`, a string of digits in JSON, as the event's own `eventId` is) and by its ref (`Subject`, null once the job's row is gone).
- `JobRef`: the public handle, `job_` plus the 32 hex digits of a UUID, such as `job_01a14f4e954e7bf68ac609f3fcad8e3d`.
  A ledger is one Acta database, and it can have a name ([Ledger identity](./operator-guide.md#ledger-identity)).
  On a named ledger every ref Acta hands out is an address, the ref plus `@` and the ledger's name (`job_01a14f4e954e7bf68ac609f3fcad8e3d@eu`), and `Bare` is the same ref without it.
  A ref Acta creates is a UUIDv7, so those sort by creation time; a job enqueued from SQL with no ref gets a random one.
  Parsing takes the bare form or an address, with the hex in any casing; a dashed or bare Guid does not parse.
  Once retention removes a job's row, a lookup by its ref finds nothing: its alerts go with it, and its events carry the numeric `JobId` until their own retention runs out.
- `IdempotencyKey`: the caller's key for a root job, unique within the namespace while the job holding it exists; retention frees it.
  A key names one job: an enqueue whose key a job already holds answers that job with `Action` `Deduplicated`, and its own input is not compared with the stored one and is dropped.
  Put whatever makes a request a different one into its key, or compare the two inputs yourself ([Same key, different input](#same-key-different-input)).
  Write a key as the job's name, a colon and the id of what the job works on (`process-order:48211`): the key is the namespace's, so a bare id is shared by every kind of job and by every kind of thing that carries that number.
  A new GUID for each call is no key, since no two calls then share one.

`ActaKey` builds a key as a URI is built: segments in order, a colon between them, a text as the result.

| Call after `ActaKey.` | Key |
| --- | --- |
| `From("process-order", order.Id)` | `process-order:1042` |
| `From("acme", "invoice", 42)` | `acme:invoice:42` |
| `From("sync-product", product.Id, product.Revision)` | `sync-product:42:3` |
| `From("invoice", 42).PerDay(day)` | `invoice:42:2026-12-29` |
| `From("invoice", 42).PerWeek(day)` | `invoice:42:2026-W53` |
| `From("invoice", 42).PerMonth(day)` | `invoice:42:2026-12` |
| `From("invoice", 42).PerHour(instant)` | `invoice:42:2026-12-31T23Z` |
| `From("invoice", 42).PerTimeBucket(TimeSpan.FromMinutes(15), instant)` | `invoice:42:PT15M:2026-12-31T23:30:00Z` |
| `From("import-file").Hashed(url)`, `From("import-file").Hashed(fileBytes)` | `import-file:` and 64 hex digits |

The result goes where a key is asked for: `o.IdempotencyKey(ActaKey.From("invoice", customer.Id).PerMonth())`.
A concurrency key and an alert's deduplication key take it as well: `o.ConcurrencyKey(ActaKey.From("customer", customer.Id))`.
Where code takes an `object`, such as a parameter of a query, write `.ToString()`.
An `ActaKey` in a job's input or a variable is stored as its text and read back as the same key.
A key that comes from outside, such as a request's header, is checked without an exception: `ActaKey.TryParse(header, out var key)` answers false where `From` would throw.
ASP.NET Core calls it for a parameter of the type, so an endpoint takes `[FromHeader(Name = "Idempotency-Key")] ActaKey key` and answers 400 for a text that is no key.
To go on from a key kept as text, load it with `ActaKey.From(stored)`; to read one piece of it, split the text, `stored.Split(':')[1]`, and a name with `name.Split('.')[1]`.
A split shows what the text holds between its separators, so an id with a colon in it, or an instant, reads as several pieces.

**Segments.**
Name every segment that makes the key its own; nothing is added for you.
A segment is a text, a whole number, a Guid, a date, an instant or another key: `ActaKey.From(order, "payment")`.
White space at both ends of a text is removed, and the rest stays as given, capitals included.
A value is a segment whatever it means: the 0 of a row that is not saved yet gives every such order the key `process-order:0`, so build the key once the id exists.
An instant is written with the fraction of a second it has, up to seven digits, so one read back from a column that keeps fewer, as PostgreSQL keeps six, can be another segment than the one in memory: build the key from the stored value.
A null or a blank segment is refused, since the jobs that then shared a key would be one job.
A colon inside a segment stays, so `("a:b", "c")` and `("a", "b:c")` are one key.

**Periods.**
`PerDay`, `PerWeek` and `PerMonth` take the present in UTC, a day of your own, or a time zone, `"UTC"` or an IANA id: `PerMonth("Europe/Ljubljana")` changes at midnight there.
Work for an earlier period passes an instant in it, `PerMonth("Europe/Ljubljana", instant)`, so a run that starts late keeps its month.
A handler can run again, after a retry or a wait, so a key it builds takes its instant from the job's input or from a recorded value and never from the clock: `PerDay("Europe/Ljubljana", order.CreatedAt)`.
The zone chooses the period and is not in the key.
Its rules are read from the host's time-zone data, as a schedule's are, so an instant gives one key on every host only while their data agree: after a country changes its clocks, a host that is not updated yet puts an instant near midnight on the other day.
Where that must never happen, work the day out yourself and pass it, `PerDay(day)`, which reads no zone.
A host without the zone's data refuses its id: a Linux image without tzdata, or Windows with ICU turned off.
`PerHour` and `PerTimeBucket` count in UTC, and a bucket holds its start and not its end.
Each call writes its own text: `PerTimeBucket(TimeSpan.FromHours(1))` covers the hours of `PerHour` under another key, so keep to one of them.
The period is in the key and nowhere else: once retention deletes the period's job, an enqueue in the same period makes a new one.
A period is one of the calendar or the clock, never "an hour since the last job": with `PerHour`, enqueues at 10:59:59 and 11:00:00 make two jobs.
Pass an instant as a `DateTimeOffset`: C# turns a `DateTime` into one by itself, and reads one without a kind as the host's local time, so its key depends on where the process runs.

**Hashes.**
`Hashed` is for an id over 128 characters, such as a URL, or for content.
It is made of the text exactly as given, white space included, the id can no longer be read from the key, and [any tool computes the same hash](#computing-a-hash-outside-acta).
Several segments are joined by colons before they are hashed, so `Hashed("a:b", "c")` and `Hashed("a", "b:c")` are one hash.
The hash and its colon take 65 of a key's 128 characters, and a period after it takes more.
Where two ids can both hold a colon, hash one of them to keep them apart: `From("payment", transactionId).Hashed(merchantId)`.
A file too large to hold in memory is hashed as it is read, and makes the key its bytes would make: `await ActaKey.From("import-file").HashedAsync(stream, ct)`.

**The older class `IdempotencyKey` is deleted in 1.2.**
It gives the keys it gave in 1.1.0, and a compiler warning; write no new call to it ([moving to `ActaKey`](./release-notes.md#moving-from-idempotencykey-to-actakey)).

A key is any text, as a customer's name is: surrounding whitespace is trimmed and the rest is kept exactly, with no case folding or normalization, so `Order-1` and `order-1` are two keys; an empty key, a control character such as a tab or a line break, and half of a surrogate pair are refused, and a key holds at most 128 UTF-16 units, which is what `string.Length` counts.
Keys are namespace-scoped, never tenant-scoped.
An enqueue for one tenant whose key another tenant's job holds is refused with `EnqueueRejectionReason.TenantMismatch`, and so is the whole batch it came in.
Where one side has no tenant the key matches: an enqueue with no tenant is answered by the tenant's job that holds its key, and a tenant's enqueue by a job with no tenant.
`ActaKey.From(tenantName, "invoice", 42)` keeps a tenant's keys apart from another tenant's.
A key used with no tenant meets one of them only when it is spelled the same, as `<job-name>:<business-key>` is for a job that has a tenant's name.
Whether a caller may see the job it is answered with is the application's check.
A key shared across definitions returns the job that holds it, whatever its definition, and a typed wait on that job throws when its definition, as this process registers it, produces a different result type.

A ref's equality compares `Value` (its `Guid`) alone: `==`, `Equals`, and `GetHashCode` treat a bare `JobRef`, `AlertRef`, or `WorkerRef` and an addressed one (`job_...@eu`) with the same UUID as equal, so refs Acta stores bare in JSON payloads or returns from outbox staging match addressed refs from `jobs.GetAsync` directly and share one `Dictionary`/`HashSet` key.
`Ledger`, `Bare`, and `ToString()` still keep the `@ledger` address for routing and `LedgerMismatchException` checks.

A `JobRef`, `WorkerRef` or `AlertRef` in a payload Acta's JSON serializer writes (a variable, a result, progress, a note's detail, a signal's value, or a job's or child's input) is stored bare and reads back bare, an address of another ledger included, so it compares equal directly (`==`) as well as by `.Bare` or `.Value`.
A ref kept as text, in a table of your own, or sent to another system stays as it was printed: print `Bare` for a value you compare or build a key from, and the address for one that must say which ledger it is in.
A custom payload serializer, and JSON options or type info of your own, as in `JobPayload.Json(value, typeInfo)`, write a ref as they write it.
A key built from a ref takes `Bare` too ([Renaming a step, variable, signal or timer](#renaming-a-step-variable-signal-or-timer)).

Every call takes a bare ref, and an address that names the ledger.
Any other address throws `LedgerMismatchException` before the ref is used, and a ledger with no name refuses every address.
Thrown inside a handler, it fails the job at once, with no retry.
Acta's HTTP API answers it 400 with the `reasonCode` `ledger-mismatch`; an endpoint of your own that passes a caller's ref to Acta maps it to a 400 itself, since unmapped it surfaces as a 500.

### Namespace vs tenant

- **Namespace: who owns and runs the work.**
  A service or work domain (`billing`, `kyc`) owning its workers, definitions, schedules, and system jobs; it is the claim filter.
  Never a customer, environment, or worker (`tenant-acme`, `prod`, `worker-a`).
- **Tenant: who the work is about.**
  Set per job at enqueue (`TenantName`, a name such as `acme-corp`), immutable, and inherited by children; a child naming another tenant is rejected unless it passes `overrideParent: true`.
  It scopes audit, queries, and `JobContext.TenantName`, never claims, schedules, idempotency, or concurrency keys.

Register tenants with `jobs.Tenants.RegisterAsync(tenantName, displayName?, description?)`; registering a name again changes nothing, and the answer's `Action` says which happened, `Applied` for a tenant the call created and `AlreadyInState` for one that was there.
Suspend, resume, or update them through the same API: `SuspendAsync`, `ResumeAsync` and `UpdateAsync` on `jobs.Tenants`, and the same pair for a namespace on `jobs.Namespaces`.
Enqueuing an unknown or suspended tenant is rejected, and `[Job(TenantRequirement = Required)]` (or `Forbidden`) makes the choice durable.
The catalog is global per store, and suspension is admission control: jobs already admitted keep running.

A tenant is not a security boundary.
Acta does not authorize callers or isolate data per tenant; your application enforces access using `JobContext.TenantName`.

### Executions and attempts

An **Execution** is one recorded run of the handler; at the default recording level the event history records one outcome event for every run.
An **Attempt** is one try that counts against retry policy when it fails.
A handler can be re-entered after a crash, retry, signal, or sleep; completed steps are not repeated.

Acta is at-least-once.
It makes durable state transitions and committed checkpoints repeat-safe; it does not make arbitrary external side effects exactly-once.
Handlers own side-effect idempotency.

### Ordering and exclusion

Claims go by priority, highest first, then next-run instant, then `JobId`.
Priority is strict, with no aging, so a sustained high-priority flood defers the low-priority tail; work that must not wait behind other work belongs in another namespace.
Concurrent claims guarantee neither FIFO nor start order, and a retry may be overtaken by later jobs.

A `ConcurrencyKey` gives mutual exclusion, not order: while one job holds the key no other job with that key is admitted, and a job that finds it held re-arms a few seconds out without spending a retry.
Admission among waiters is unordered and unbounded, and the exclusion lasts as long as the lease.
So a backlog of short jobs on one key drains slowly.
A waiter is claimed, finds the key held and is put a few seconds out, and it is not tried sooner when the holder ends early: the key stands free while its backlog waits, and each such attempt is a claim and a completion that ran no handler.
`ConcurrencyLimit` and `RateLimit` are covered under [handler policy](#handler-policy-lives-elsewhere).

| Level | What it gives you | How you get it |
| --- | --- | --- |
| **Best-effort serial dispatch** | One job at a time in a namespace, roughly in due order, not strict FIFO. | One worker process, `MaxConcurrentExecutors = 1`, equal priority, jobs due immediately. |
| **Bounded unordered work** | At most N jobs at a time per key, unbounded wait for any one job. | `ConcurrencyKey`, sized by `[Job(ConcurrencyLimit = N)]`. |
| **Strict ordered processing** | Item N+1 starts only after item N finished: succeeded, failed for good, or cancelled. | A lane: `.Lane("customer-42")` on the enqueue, or `[Job(Lane = "...")]`. |

For one job at a time per customer or aggregate, prefer a lane: it adds order, its waiting jobs cost the claim nothing, and the next job becomes ready in the transaction that ends the one before it, so a backlog drains as fast as its jobs run.
A bare key fits when order must not hold work up, since a lane's failing head blocks the lane until it succeeds or exhausts `MaxAttempts`.

### Lanes

A lane runs its jobs one at a time, in enqueue order, like an SQS FIFO message group.
A job joins one through `.Lane("customer-42")` on the enqueue or `[Job(Lane = "...")]` on its definition, and the enqueue's lane wins.
A lane name is a name, scoped to the namespace.
Different lanes run in parallel.

Only the head is claimable; the jobs behind it wait as `Blocked` and cost the claim nothing.
When the head reaches Succeeded, Failed on its last attempt, or Cancelled, the next job becomes Ready in the same transaction.

- A failing head holds its lane through its retries.
  If item N+1 must not run after item N failed, cancel the rest of the lane or decide in a coordinator job.
- Anything that holds the head holds the lane: a delay, a sleep, a reschedule, a pause, a wait on a signal or children, or a definition no running worker supports.
- Enqueue order is commit order: enqueue locks the lane until the enqueuing transaction commits.
- Priority does not reorder a lane, and concurrency and rate limits still apply to its head.
- Restart runs a finished laned job again in place, right after the job running now: it keeps its enqueue order, so it overtakes every member still queued behind the head.
  To run it after them, enqueue it again instead.
- A child cannot join an unfinished ancestor's lane, children do not inherit a lane, and a schedule cannot target a laned definition.
  Waits across lanes can form a cycle Acta cannot see; give them a timeout.
- Execution stays at-least-once: cancelling or recovering a running head can let the next job start while the old handler still finishes.

### Names from your own identifiers

A lane, a tenant, a tag, a schedule and a sequence take a name: lowercase segments of `[a-z0-9][a-z0-9_-]*` that end in a letter or a digit, joined by `.`, up to 128 characters, 64 for a sequence, with `sys` and `sys.` reserved.
An identifier of your own, a printer's code or a customer's, may hold more than that, and `ActaName` makes a name of it:

```csharp
await jobs.EnqueueAsync(new PrintLabel(printer.Id), o => o.Lane(ActaName.From("printer", printer.Code)));

var lane = printer.Code.ToActaName();                        // one text
var customers = ActaName.From("customer", 42);               // customer.42: a whole number, a Guid or a DateOnly is a segment too
var series = ActaName.From("invoice", shop.Code, 2026);      // as many segments as it takes, joined by dots
var asItIs = ActaName.IsValid(printer.Code);                 // whether it needs no conversion
```

| Text | Name |
| --- | --- |
| `printer-a`, `Printer-A` | `printer-a` |
| `Printer/A`, `Printer A` | `printer-a` |
| `"printer"` and `Hall 2/A` | `printer.hall-2-a` |
| `ana@shop.example` | `ana-shop.example` |
| `Črpalka 3` | `crpalka-3` |
| `Straße 12` | `strasse-12` |
| `Đuro & Ørsted` | `duro-orsted` |
| `a..b` | `a.b` |
| `Hall 2.Printer/A`, or `Hall 2` and `Printer/A` on two lines | `hall-2.printer-a` |
| `///`, a blank text | `default` |

- **Two identifiers can give one name**, as `Printer/A` and `Printer A` do.
  So do `-5` and `5`, since a sign at the start is punctuation like any other, two texts that begin with the same 128 characters, and `Склад 1` and `Офис 1`, of which only the `1` is kept.
  They then share a lane, a tenant or a counter, so convert only identifiers that stay apart without their punctuation, accents and letter case, and use an id of your own, such as the row's number, or `ActaName.Hashed`, for the others.
- **A letter of the Latin script gives its ASCII spelling**, in lowercase: `Črpalka` gives `crpalka`, `Straße` gives `strasse`, `Rĳn` gives `rijn`, `Kɔfi` gives `kofi` and `Tamaziɣt` gives `tamazight`.
  A full-width letter or digit gives the ASCII one, and [the table](#converting-a-name-outside-acta) lists every letter that is kept.
- **A dot or a line break in a text starts a new segment, and each segment is converted by itself.**
  An empty segment or line is left out, so `a..b` gives `a.b`, and `("shop", "nova.gorica")` and `("shop", "nova", "gorica")` are one name.
- **It never throws.**
  What a name cannot hold is discarded, a letter with no Latin form included, a segment with nothing left is left out, and a name longer than 128 characters is cut.
  A text with nothing left at all gives `default`, so every identifier written in another script shares that one name, and after a word of your own it leaves the word alone: `("shop", "Москва")` and `("shop", "Казань")` are both `shop`.
  Use the row's number or `ActaName.Hashed` for those, above all for a tenant.
- **`ActaName.Hashed(printer.Code)` keeps every identifier apart.**
  It gives the [64 hex digits](#computing-a-hash-outside-acta) of the hash of all it is given, so nobody can read the code from the name, and it refuses a missing code, which every printer without one would share.
  Several segments are joined by colons before they are hashed, as [in a key](#three-identities), so `Hashed("a:b", "c")` and `Hashed("a", "b:c")` are one name.
  Put a readable word in front with `ActaName.From("printer", ActaName.Hashed(printer.Code))`; `From` never adds a hash by itself.
- **What takes the name still checks it.**
  A name under `sys.` is Acta's own and stays as it is, so a lane refuses it, and a sequence refuses a name longer than 64 characters, which a hash alone just fits and a hash after a prefix does not.
- **The conversion never changes once it has shipped**, so a text gives the same name in every process and every version.
  It reads no table of the runtime's, so the name is also the same on every runtime, operating system and globalization setting, and [another language makes it](#converting-a-name-outside-acta) from a few steps.
- **An application that replaces a conversion of its own** switches while the lanes of the identifiers whose name changes are empty, requests staged in an outbox included: jobs waiting under the old name and new ones under the new name run side by side.
  A tenant or a counter that exists keeps the name it has: under another name it is another tenant, and the counter starts at 1 again.

#### A name or a key

`ActaName` and `ActaKey` are made alike and differ on purpose:

| | `ActaName` | `ActaKey` |
| --- | --- | --- |
| For | a lane, a tenant, a tag, a schedule, a sequence | an idempotency key, a concurrency key, an alert's deduplication key |
| Segments are joined by | a dot | a colon |
| Characters | `a-z`, `0-9`, `-` and `_`, and a segment begins and ends with a letter or a digit | any text, with its case; only a control character and half of a surrogate pair are refused |
| A segment's text | converted: lowercase, marks removed, everything else one `-` | kept as given, trimmed at both ends |
| A `-`, `.`, `_` or `:` at an end | dropped, at the ends of every segment | kept: a key is an identity, so `customer:-5` is not `customer:5` |
| A null or blank segment | left out | refused |
| A text that is too long | cut at 128 characters | refused |
| `Hashed` | the hash alone, 64 hex digits | one more segment, the same hash |
| The result | a `string` | an `ActaKey`, a `string` wherever one is asked for |

A key refuses where a name leaves out, because a missing segment of a key makes two orders one job, of which the second never runs, while a missing segment of a name puts two printers into one lane.
`Hashed` refuses a missing id in both, since every missing id would share one hash.
The separators differ so that a name fits inside a key: a job's name holds dots and never a colon, so `ActaKey.From("send-invoice.v2", 42)` is `send-invoice.v2:42`.

### Converting a name outside Acta

`ActaName.From` reads no table of the runtime it runs on, so another language makes the same name of the same text, from these steps and one table:

1. Write each segment as text, as step 1 of [a hash](#computing-a-hash-outside-acta) writes it, and take a missing one as empty.
   The segments are not joined here: each goes through steps 2 to 6 by itself.
2. Lowercase `A` to `Z`, and no other letter.
3. Split the text at each `.` and at each line break: U+000A, U+000C, U+000D, U+0085, U+2028 and U+2029.
4. From both ends of a piece take off white space, `-` and `_`, in whatever order they stand there.
   White space is U+0009, U+000B, U+0020, U+00A0, U+1680, U+2000 to U+200A, U+202F, U+205F and U+3000.
5. A piece made only of `a` to `z`, `0` to `9`, `-` and `_` that begins and ends with a letter or a digit stays as it is.
6. Any other piece is read one UTF-16 code unit at a time.
   `a` to `z` and `0` to `9` are kept, and a letter of the table gives all the letters its row begins with, as `ß` gives `ss`.
   A full-width letter or digit, U+FF10 to U+FF19, U+FF21 to U+FF3A and U+FF41 to U+FF5A, gives the ASCII one 0xFEE0 below it, a letter in lowercase.
   A combining mark, U+0300 to U+036F, is left out.
   Anything else gives `-`, or `_` where it is `_`, unless what the piece has given so far is empty or ends in `-` or `_`.
   Then take each `-` and `_` off the end of what the piece gave.
7. Join what the pieces gave with `.`, in the order of the segments and without a piece that gave nothing, cut the name at 128 characters, take each `.`, `-` and `_` off its end, and write `default` where nothing is left.

```text
a ÀÁÂÃÄÅàáâãäåĀāĂăĄąƏǍǎǞǟǠǡǺǻȀȁȂȃȦȧȺəᴀᶏḀḁẚẠạẢảẤấẦầẨẩẪẫẬậẮắẰằẲẳẴẵẶặⱥ
aa Ꜳꜳ
ae ÆæǢǣǼǽᴁ
ao Ꜵꜵ
au Ꜷꜷ
av ꜸꜹꜺꜻ
ay Ꜽꜽ
b ƀƁƂƃɃɓʙᴃᵬᶀḂḃḄḅḆḇ
c ÇçĆćĈĉĊċČčƇƈȻȼɕᴄḈḉꞒꞓ
d ÐðĎďĐđƉƊƋƌȡɖɗᴅᴆᵭᶁᶑḊḋḌḍḎḏḐḑḒḓꝱꝹꝺ
db ȸ
dz ǄǅǆǱǲǳʣʥ
e ÈÉÊËèéêëĒēĔĕĖėĘęĚěƎƐǝȄȅȆȇȨȩɆɇɛᴇᶒᶓḔḕḖḗḘḙḚḛḜḝẸẹẺẻẼẽẾếỀềỂểỄễỆệⱸ
f ƑƒᵮᶂḞḟꜰꝻꝼ
ff ﬀ
ffi ﬃ
ffl ﬄ
fi ﬁ
fl ﬂ
g ĜĝĞğĠġĢģƓǤǥǦǧǴǵɠɡɢʛᶃḠḡꞠꞡꞬ
gh Ɣɣ
h ĤĥĦħȞȟɦɧʜḢḣḤḥḦḧḨḩḪḫẖⱧⱨꞪ
hv ƕǶ
i ÌÍÎÏìíîïĨĩĪīĬĭĮįİıƖƗǏǐȈȉȊȋɨɩɪᵻᶖḬḭḮḯỈỉỊịꞮ
ij Ĳĳ
j ĴĵǰȷɈɉɟʝᴊꞲ
k ĶķƘƙǨǩᴋᶄḰḱḲḳḴḵⱩⱪꝀꝁꝂꝃꝄꝅꞢꞣ
l ĹĺĻļĽľĿŀŁłƚȴȽɫɬɭʟᴌᶅḶḷḸḹḺḻḼḽⱠⱡⱢꝆꝇꝈꝉꝲꞭ
lj Ǉǈǉ
ll Ỻỻ
ls ʪ
lz ʫ
m ɱᴍᵯᶆḾḿṀṁṂṃⱮꝳ
n ÑñŃńŅņŇňŉŊŋƝƞǸǹȠȵɲɳɴᵰᶇṄṅṆṇṈṉṊṋꝴꞐꞑꞤꞥ
nj Ǌǋǌ
o ÒÓÔÕÖØòóôõöøŌōŎŏŐőƆƠơǑǒǪǫǬǭǾǿȌȍȎȏȪȫȬȭȮȯȰȱɔᴏṌṍṎṏṐṑṒṓỌọỎỏỐốỒồỔổỖỗỘộỚớỜờỞởỠỡỢợⱺꝊꝋꝌꝍ
oe Œœɶ
oi Ƣƣ
oo Ꝏꝏ
p ƤƥᴘᵱᵽᶈṔṕṖṗⱣꝐꝑꝒꝓꝔꝕ
q ĸʠꝖꝗꝘꝙ
qp ȹ
r ŔŕŖŗŘřƦȐȑȒȓɌɍɼɽɾʀᵲᵳᶉṘṙṚṛṜṝṞṟⱤꝵꝶꞦꞧ
s ŚśŜŝŞşŠšſȘșȿʂᵴᶊṠṡṢṣṤṥṦṧṨṩẛẜẝⱾꜱꞨꞩꟅ
ss ßẞ
st ﬅﬆ
t ŢţŤťŦŧƫƬƭƮȚțȶȾʈᴛᵵṪṫṬṭṮṯṰṱẗⱦꝷꞆꞇ
th ÞþᵺꝤꝥꝦꝧ
ts ʦ
u ÙÚÛÜùúûüŨũŪūŬŭŮůŰűŲųƯưƱǓǔǕǖǗǘǙǚǛǜȔȕȖȗɄʉʊᴜᵾᶙṲṳṴṵṶṷṸṹṺṻỤụỦủỨứỪừỬửỮữỰự
ue ᵫ
v ƲʋᴠᶌṼṽṾṿỼỽⱱⱴꝞꝟ
vy Ꝡꝡ
w ŴŵʷᴡẀẁẂẃẄẅẆẇẈẉẘⱲⱳ
x ᶍẊẋẌẍ
y ÝýÿŶŷŸƳƴȲȳɎɏʏẎẏẙỲỳỴỵỶỷỸỹỾỿ
z ŹźŻżŽžƵƶȤȥɀʐʑᴢᵶᶎẐẑẒẓẔẕⱫⱬⱿꟆ
```

Each row is what its letters give, a space, and the letters.
The table holds the letters of the Latin script that Unicode's Latin-ASCII table spells in ASCII, each with its other case.
It also holds the letters of living alphabets that Unicode's table leaves out: `ə` (U+0259) gives `a`, `ɔ` (U+0254) gives `o`, `ɣ` (U+0263) gives `gh`, `ǝ` (U+01DD) gives `e`, `ʊ` (U+028A) gives `u` and `ʷ` (U+02B7) gives `w`.
With them it keeps every letter of the alphabets in Unicode's locale data (CLDR 49), but for those no ASCII letter stands for: the click letters, U+01C0 to U+01C3, the glottal stop, U+0294, and the saltillo, U+A78B and U+A78C.
Two letters are not printed in the table, because they read as `Å` and as `K` and a tool that normalizes text turns them into those: add the Angstrom sign, U+212B, to the row of `a`, and the Kelvin sign, U+212A, to the row of `k`.
A letter that is in no row, such as one of another script, is among the "anything else" of step 6.

A port is checked over every code unit.
For each one from U+0000 to U+FFFF, here `c`, write a line: its number as four uppercase hex digits, `=`, six names joined by `|`, and a line feed.
The six names are, in this order:

1. of the text `a`, `c`, `b`, written one after another;
2. of the text `c`, `a`, `b`;
3. of the text `a`, `b`, `c`;
4. of the three segments `a`, `c` and `b`;
5. of the text `c`, `a--b`;
6. of the text `a--b`, `c`.

The lines hold ASCII alone.
The SHA-256 of those lines is `483fcc5cac00b0eaa358433a08516b179eb6ac80fbaacda264a77540fcaeee14`.

That check reads one character at a time, so a port also gives these names:

| Text | Name |
| --- | --- |
| `- a--b -` | `a--b` |
| `a--b!` | `a-b` |
| `a_ -b` | `a_b` |
| `a -_b` | `a-b` |
| 127 times `x`, then `ß` | 127 times `x`, then `s` |
| 126 times `x`, then `/ß` | 126 times `x`, then `-s` |
| 127 times `x`, then `/ß` | 127 times `x` |
| two segments: 126 times `x`, and `ß` | 126 times `x`, then `.s` |
| two segments: 127 times `x`, and `b` | 127 times `x` |
| two segments: an empty one, and `b` | `b` |
| `///` | `default` |

The steps and the table never change, since the names made with them are stored.

### Computing a hash outside Acta

`Hashed` of an `ActaKey` and `ActaName.Hashed` make the same hash of the same segments, and another language or a query can make it too:

1. Write each segment as text: a text exactly as it is, white space and case included, a whole number in decimal digits with a `-` before a negative one, a Guid in lowercase with its dashes, a date as `2026-12-29`, and an instant in UTC as `2026-12-29T07:00:00Z`.
   An instant has a fraction of a second only where there is one, of up to seven digits and without the zeros at its end: a quarter of a second later is `2026-12-29T07:00:00.25Z`.
2. Join the segments with a colon.
3. Take the SHA-256 of the text's UTF-8 bytes, with no byte-order mark, and write it as 64 lowercase hex digits.

Bytes are hashed as they are, so the hash of a file's content is the checksum other tools print for it.

In a key, what stands before the hash is not part of it.
So `ActaKey.From("sync").Hashed("north", 7)` is `sync:` and the hash of `north:7`, `ActaName.Hashed("north", 7)` is that hash alone, and each of these prints it:

```bash
printf 'north:7' | sha256sum
```

```sql
-- PostgreSQL
SELECT encode(sha256(convert_to('north:7', 'UTF8')), 'hex');

-- SQL Server: the collation makes the bytes UTF-8.
SELECT LOWER(CONVERT(varchar(64), HASHBYTES('SHA2_256',
    CONVERT(varchar(max), N'north:7' COLLATE Latin1_General_100_BIN2_UTF8)), 2));
```

The algorithm never changes, since names and keys made with it are stored.

### Steps, variables, signals and timers

`JobContext` exposes named durable state that belongs to the parent job and shares its claim, lease, retry, cancellation, and event lifecycle.

| What | Table | Model |
| --- | --- | --- |
| Step | `steps` | Named run-once work. A succeeded step returns its stored result on replay instead of running the body again. Writes on the step's transaction commit with that record. |
| Variable | `checkpoints` (kind `variable`) | Durable per-job value and compute-once cache. |
| Signal | `checkpoints` (kind `signal`) | External release point. `WaitSignalAsync` parks until `IJobs.RaiseSignalAsync` sets the named signal. |
| Timer/Sleep | `checkpoints` (kind `timer`) | Durable wait. `SleepAsync` / `SleepUntilAsync` free the executor and resume when due. |
| Lock | `locks` | Handler-facing mutual exclusion through `RunWithLockAsync`. |
| Alert | `alerts` | Operator-facing incident row raised manually or projected from failures. |

Use a child job when work needs its own claim, retry, status, cancellation, lineage, or operator visibility.
Use a step when work is part of one parent job's internal state machine.

### Wait deadlines

A signal or child wait can take a timeout (`WaitSignalAsync(name, timeout)`, `WaitChildAsync(child, timeout)`), and a wait that can time out answers an outcome.
A signal wait can take an instant instead (`WaitSignalAsync(name, until)`), stored as its expiration, so several waits can share one deadline; one first armed at or past it times out at once.
The deadline is database time, armed once at the first wait and never extended by replays.
On expiry the wait is expired for good: the outcome reports `TimedOut`, `ThrowIfTimedOut()`, `ThrowIfFailed()` or `ValueOrThrow()` on it fails the job at once with no retry, and a late signal or child outcome never revives the wait.
A signal's deadline is the cutoff: a raise at or after it answers `Rejected` (`Reason` `wait-expired`, the constant `SignalRejectionReasons.WaitExpired`) whether or not the job has woken yet, or `job-finished` once the job has finished, and a signal raised before it is delivered however late the job re-enters.
A child that lands after the deadline but before its parent re-enters still counts: its work is done.
A child group waited with a timeout shares one deadline, and expiry cancels only the members still running.

A wait is not raced with `Task.WhenAny`.
A wait that is still pending ends the attempt by throwing, so the task the race hands back says nothing about which thing happened first, and the job parks on that one wait: a sleep raced as a timeout can come due with the job still parked on the signal.
A handler that goes on after the race and returns fails the job at once, or succeeds without having waited when it returns before the wait's call has come back.
Give the wait its timeout and read the outcome; where the job goes on at the first of several events, every sender raises one signal, with a value that says which event it was.
`ACTA0162` warns at build where a wait is handed to `Task.WhenAny`, a list the handler filled with waits included.
`Task.WhenAll` over signal waits or child waits does complete: the job needs all of them and parks on one at a time, so a timeout on another is noticed only when the job next wakes.

### Schedules, workers, and providers

A **Schedule** is catalog metadata plus the work it delivers: by default a fresh root job of kind `occurrence` per admitted occurrence (`PerOccurrence`), or with `[Job(ScheduledDelivery = ScheduledDelivery.Permanent)]` one permanent job per definition, which sits `Idle` between firings.
[Scheduling and calendars](./scheduling.md) is its home.

A **Worker** is a peer process loop: it starts in a namespace its build has deployed in, heartbeats, claims ready rows, executes handlers, and refreshes leases.
There is no leader or control-plane service.

A **Provider** is the durable SQL backend.
SQL Server and Postgres are the distributed providers; SQLite is the embedded single-node provider used heavily by how-tos, demos, tests, and local exploration.

## Handler contract

Canonical contract for declaring, discovering, validating, and invoking Acta job handlers.
Reference for application developers writing handlers and for framework contributors implementing the generator, runtime invoker, and diagnostics.

A handler is valid when its `[Job]` placement and compile-time signature match one of the supported forms below.

### Core principle

A job handler has one input, a single parameter or several the generator folds into one record, and zero or one durable result.
The declared compile-time signature is the contract; runtime values do not decide whether a result exists.

```csharp
public Task Run(SendEmail request, CancellationToken ct);              // no durable result
public Task<ReceiptResult> Run(SendReceipt request, CancellationToken ct);   // durable result; returning null stores none
```

The generator emits descriptors from the declared signature.
The runtime uses those descriptors and does not infer result behavior from return values at invocation time.

### Execution semantics

Execution is at-least-once: a crash, a lease expiry, a failed completion write, or a shutdown re-runs the attempt, and an operator restart or a database restore can re-run work whose external effects already happened, so a handler must tolerate the same input more than once.
Acta makes state transitions durable, not external effects single; use idempotency keys, durable steps, `atMostOnce: true`, and reconciliation.
A step is replay-safe only once its result is recorded, so a crash between an external effect and the recording re-runs the effect.
In the ledger's database, [use the step's transaction](#using-the-database-in-a-step) to commit the write and the record together.

Names given to steps, signals, timers, variables, children, and child groups are persisted keys: renaming one makes a new one (see [renaming a step, variable, signal or timer](#renaming-a-step-variable-signal-or-timer)).
Durable state belongs to the job, not to one fire, so a permanent job's succeeded step replays its stored result on the next fire: put the fire or the period in the step's name (`$"plan.{ctx.FiringId:N}"`).
`ctx.ResetStateAsync` clears every step, variable and signal of the job at once and is for the rare handler that must drop them all; do not call it unless you know what it takes away.
Durable state does not follow the job's input either.
An operator can update the input of a job that is not executing, and neither the update nor a restart touches a step that succeeded: it returns what it computed from the old input, and signals, variables and children stay as they are.
A job whose work must run again from a changed input is enqueued as a new job ([what each verb does](./operator-guide.md#what-each-verb-does-from-each-status)).

A step name names one step of the job, so a step that runs once for each item takes the item into its name:

```csharp
foreach (var line in order.Lines)
{
    await ctx.RunStepAsync($"send-{line.Id}", step => mail.SendAsync(line, step.IdempotencyKey, ct));
}
```

Under one name for every item, `"send"`, only the first item is sent: each later pass finds the step recorded and returns its result without running its body.
If the calls overlap, the second throws `StepFailedException` before its body runs.
Even under `Task.WhenAll` the first call can finish before the second starts, in which case the second replays it.
A sleep and a signal wait follow the same rule: under one name only the first pass sleeps, and every later pass gets the first signal's value, or its timeout, at once.
`ACTA0158` warns at build when a step, a sleep or a signal wait in a loop has a name with nothing of the pass in it, and stays silent for one after which the loop always ends, by a `return`, a `throw` or a `break`.

Retention follows the same rule.
By default (`ScheduledDelivery.PerOccurrence`), each admitted occurrence is a fresh root job (`JobKind.Occurrence`) with the definition's default input (`new TInput()` serialized when the definition deploys, or a dynamic schedule's own input; the occurrence instant is `ctx.TriggeringSchedules[0].OccurrenceAtUtc`), its own steps, children, retries, and retention, and `MaxOutstanding` bounds how many of one schedule's roots may be unsettled at once ([delivery and capacity](./scheduling.md#delivery-and-capacity)).
By contrast, a definition that opts into `ScheduledDelivery.Permanent` reuses one permanent job across firings: it keeps its steps for as long as its definition is live ([retention](./operator-guide.md#retention)), and holds the direct children it started until it has finished and is due, which an `Idle` permanent job never is, so a child or a step it names per period is never deleted while it runs.

```csharp
[Job("import-files")] // PerOccurrence (default): a fresh root per occurrence
[Schedule("hourly", "PT1H", MaxOutstanding = 1)]
public async Task ImportFiles(JobContext ctx)
{
    // One root per admitted hour: its children and steps belong to it, and retention purges it once it is terminal.
    // A manual trigger carries no occurrence, so a step freezes the hour once for every re-entry.
    var hour = await ctx.RunStepAsync(
        "hour",
        step => Task.FromResult(ctx.TriggeringSchedules.Count > 0 ? ctx.TriggeringSchedules[0].OccurrenceAtUtc : DateTime.UtcNow)
    );
}
```

A step retries through its job.
A retryable failure that escapes the handler spends one of the job's `MaxAttempts`.
If another attempt is allowed, it waits out `Backoff`, replays the steps that succeeded and runs this one again.
A permanent failure ends the job at once.
Wait, sleep or wait for a child before the step's first database ask.
On resume the body runs again up to the wait, which returns what it already has and charges nothing.
From the first ask the step refuses all three.
An at-most-once body refuses them from the start.

The budget is the job's, and `ctx.FailureCount` is what it had spent when this execution began, whichever step threw.
A sleep, a wait or a step that completed between two failures takes nothing back; only a success, a restart, and a permanent job's next firing set the count to 0.
A long workflow whose stages should each get their own tries runs each stage as a child job, which has a budget of its own, or raises `MaxAttempts`.

#### Compensating on the last attempt

`ctx.IsLastAttempt` is true when a retryable failure of this attempt would end the job for good, or on a permanent job its current firing (the next firing starts with a fresh budget): the failures already charged leave no `MaxAttempts` budget for a retry, or the retry's backoff would land past a `Strict` deadline.
It counts charged failures, `ctx.FailureCount`, not `ctx.ExecutionNumber`, which also rises on resumes that spend nothing.
The completion reads the time left to a `Strict` deadline again when it lands, so when that time is close to the backoff the answer can change between the read and the landing.

```csharp
await ctx.RunStepAsync("reserve-stock", step => ReserveStockAsync(ct));
try
{
    await ctx.RunStepAsync("charge-card", step => ChargeCardAsync(step.IdempotencyKey, ct));
}
catch (Exception ex) when (ctx.EndsJob(ex))
{
    await ctx.RunStepAsync("release-stock", step => ReleaseStockAsync(ct));
    throw;
}
```

`ctx.EndsJob(ex)` answers what the worker will do with the exception: true for `ctx.FailAsync` and `CancelAsync`, an expired wait, an interrupted step, a non-retryable exception (`StepFailedException`, `NotSupportedException`, `NotImplementedException`, a waited job's failure, timeout or missing result rethrown by `ThrowIfFailed`, `ThrowIfAnyFailed` or `ValueOrThrow`, and a type the application declared with `DoNotRetry`), an exception that wraps a control-flow exception of this attempt (an aggregate only when every exception it holds does), and any other error when `IsLastAttempt` is true; false for a wait, sleep, reschedule or pause, which end only the attempt, and for the exception of a cancelled attempt.

Compensation in a catch is best effort.
A worker crash or a lost lease on the last attempt skips the catch block, and a reclaim can spend the budget and fail the job with no handler code running, so the compensation is an idempotent step of its own.
Work whose compensation must happen runs the risky part as a child job, and the parent compensates when the child lands `Failed`: `WaitChildAsync` survives crashes.

#### Guarding a side effect against a repeat

A crash between an outside effect and the step's record runs the body again.
Two guards cover that window, and each fits a different provider:

| Guard | Use it when | After a crash in the window |
| --- | --- | --- |
| An idempotency key, `step.IdempotencyKey` | The provider deduplicates by a key you send, or can be searched by one. | The body runs again and the provider recognises the repeat, or the body finds its effect and does not repeat it. The strongest guard where the provider deduplicates, because the provider decides. |
| An at-most-once step, `atMostOnce: true` | The effect can be neither asked about nor repeated. | The body never runs again: the step is interrupted, and a person or the handler reconciles. |

A key usually prevents the repeat, and a provider that forgets its keys can still let one through.
An at-most-once step never repeats on a retry or after a crash and can leave the effect undone, and it records that the outcome is unknown.
An operator's restart runs one again that failed outright.
A `ctx.ResetStateAsync` deletes its record with every other step's, so after a reset its body can run again.
Neither is exactly-once.

#### The step's idempotency key

Write `step => ...` to take the step in the body.
Omit the parameter when the body needs nothing from the step.
`step.IdempotencyKey` is a key for the step's outside effect, and it never changes.
It is made from the job's UUID and the step's name and from nothing else, so every run of the step's body sends the key its first run sent: after a retry, a crash, a reclaim, a restart, a later firing of a permanent job, a `ctx.ResetStateAsync`, and a deploy that adds `atMostOnce: true` or `recordStart: true` to the step.
The key is a UUID (version 8) in its dashed lowercase form, 36 characters, so it fits a provider that takes only a UUID or caps a key near 36 characters.
`step.IdempotencyKeyFor("refund")` gives each of several effects in one body a key of its own, and `IJobs.ListStepsAsync` reads a step's key back as `IdempotencyKey`, to find its effect at the provider.
The list shows the step's own key; a key made with a discriminator is computed from the job's UUID, the step's name and the discriminator ([the key's derivation](#the-keys-derivation)).

```csharp
var charge = await ctx.RunStepAsync(
    "charge-card",
    step => payments.CreateAsync(
        new PaymentIntentCreateOptions { Amount = order.AmountCents, Currency = "eur", Customer = order.CustomerId },
        new RequestOptions { IdempotencyKey = step.IdempotencyKey },
        ct));
```

Three rules shape such a step, shown here with Stripe's behaviour:

- **A provider keeps a result under its key.**
  Stripe keeps it at least 24 hours and answers a repeat with the first result, failures included.
  A declined card stays declined under its key, so charging again needs a new step or a new job, not a retry.
- **A provider refuses other parameters under one key.**
  Build the call from the job's input, never from the clock or a fresh read, so a repeat sends what the first call sent.
- **A key from the business operation stays the stronger choice where one exists.**
  Two jobs for one order have two step keys, so an order that can be enqueued twice is charged under a key of the order's own, or the enqueue carries the order's idempotency key.

A write on [the step's transaction](#using-the-database-in-a-step) needs no key.
For a write apart from the step, use its key in any database.
Keep the key in a unique column of the row the step writes, and a repeat writes nothing new:

```csharp
await ctx.RunStepAsync("record-payment", async step =>
{
    // payments.idempotency_key is unique, so a repeat of the step inserts no second row (PostgreSQL and SQLite syntax).
    await db.ExecuteAsync(
        "INSERT INTO payments (idempotency_key, order_id, charge_id) VALUES (@key, @order, @charge) "
            + "ON CONFLICT (idempotency_key) DO NOTHING",
        new { key = step.IdempotencyKey, order = order.Id, charge = charge.Id });
});
```

A write that cannot be repeated by itself, such as adding to a balance, commits in one transaction with an insert into a table of applied keys: when the key is already there, the step's transaction writes nothing.

A provider that keeps no keys and can be searched is asked inside the body.
Send the key as a reference of the effect, look the effect up by it first, and act only when nothing is found:

```csharp
var chargeId = await ctx.RunStepAsync("charge-card", async step =>
    await bank.FindChargeAsync(step.IdempotencyKey, ct)
    ?? await bank.ChargeAsync(order.Amount, reference: step.IdempotencyKey, ct));
```

The lookup narrows the window and does not close it: an attempt whose lease expired can still be mid-call when the next one asks, and a provider that answers late can miss an effect it has.

A step that is meant to act again takes a name of its own.
A permanent job that calls `ctx.ResetStateAsync` runs its steps again at every firing, and a step that keeps one name sends the same key at every firing, so a provider that still holds the key answers with the first firing's result and takes no new charge.
Name such a step by its firing, `$"charge.f{ctx.FiringId:N}"`, or by its period, `$"charge-{period}"`: each firing, or each period, then has a key of its own, and an attempt killed after its reset runs the step again under the key it first sent.
A discriminator separates the effects of one body and does not make a recorded step run again: under one step name, `step.IdempotencyKeyFor($"{ctx.FiringId:N}")` sends a new key at each firing only when the job also resets its state.
A charge per period can also be a `PerOccurrence` job, where every firing is a new job and so has new step keys.
`ACTA0160` warns at build when the handler of a permanent job calls `ResetStateAsync` and a step of one fixed name there reads its key.
Runnable version: [`learn/200-durable-execution/225-step-idempotency-key`](../learn/200-durable-execution/225-step-idempotency-key/).

#### The key's derivation

The derivation is fixed from 1.0.1 and does not change again, because providers hold effects under the keys it gave ([freeze policy](./compatibility-and-support.md#freeze-policy)).
It is written here whole, so that a key can be computed outside Acta:

1. The text starts with the job's UUID as 32 lowercase hexadecimal digits with no dashes, which is the job's ref without its `job_` prefix and without a ledger's `@name`.
2. A `/` follows, then the step's name as it is stored, which is how the step list shows it: the handler's name with the white space of step 3 removed from its ends and its letters lowercased.
   A stored name holds at most 128 characters, all ASCII: segments of `[a-z0-9][a-z0-9_-]*` that end in a letter or a digit, joined by `.`.
3. For `IdempotencyKeyFor(discriminator)`, a second `/` follows, then the discriminator with the white space at its two ends removed and nothing else changed: its case, its inner spaces and the composition of its accented letters stay as given.
   The white space removed is what .NET's `string.Trim()` removes, the characters of Unicode's `White_Space` property: U+0009 to U+000D, U+0020, U+0085, U+00A0, U+1680, U+2000 to U+200A, U+2028, U+2029, U+202F, U+205F and U+3000.
   U+200B and U+FEFF are not among them and stay.
   After the trim a discriminator holds at most 128 UTF-16 code units, and one that is then empty, or holds a `/`, a control character (U+0000 to U+001F, U+007F to U+009F) or a surrogate without its pair, is refused.
4. The text has no `/` at its end and no other separator, and a name holds no `/`, so the text of a plain key is never the text of a discriminated one.
5. The text is encoded as UTF-8, with no byte order mark, and hashed with SHA-256.
6. The key is the first 16 bytes of the hash, in the order the hash gives them, with two fields set as RFC 9562 sets them for a version 8 UUID: counting bytes from 0, the high four bits of byte 6 become `1000`, and the high two bits of byte 8 become `10`.
7. The 16 bytes are written as 32 lowercase hexadecimal digits in the groups 8-4-4-4-12, joined by `-`: 36 characters.

For the job `job_0192f3c45b6a7d8e9f0123456789abcd` and the step `charge-card`:

| Part | Value |
| --- | --- |
| Text | `0192f3c45b6a7d8e9f0123456789abcd/charge-card` |
| SHA-256 | `300858f800b593695a861fc50d20791d8f4c896dcb3fc48a1400c3c699756ab4` |
| `step.IdempotencyKey` | `300858f8-00b5-8369-9a86-1fc50d20791d` |
| Text with the discriminator `refund` | `0192f3c45b6a7d8e9f0123456789abcd/charge-card/refund` |
| `step.IdempotencyKeyFor("refund")` | `5aca0992-8e50-8700-9eb6-5b937fa5624b` |

In a shell: `printf '%s' '0192f3c45b6a7d8e9f0123456789abcd/charge-card' | sha256sum`.
`tests/Acta.Tests/Context/StepContextTests.cs` holds these two keys and more as fixed values.

<a id="database-steps"></a>

#### Using the database in a step

Run the step with `ctx.RunStepAsync`.
Ask `step` for the connection and transaction to commit a write in the ledger's database with the step's record.
On replay Acta returns the stored result without running the body, so the same debit needs no separate table of applied keys.

```csharp
await ctx.RunStepAsync("deduct-balance", async step =>
{
    var connection = await step.GetDbConnectionAsync();
    var transaction = await step.GetDbTransactionAsync();
    await connection.ExecuteAsync(
        "UPDATE accounts SET balance = balance - @amount WHERE id = @id",
        new { amount, id }, transaction);
});
```

**Before the first database ask, use `ctx` as usual.**
A wait can suspend the job unless the step runs at most once.
Set a variable or enqueue a job here and that write stands even if the step later rolls back.
Give an outside call an idempotency key, since the body can run again.
Until the first ask the step holds no connection or transaction.

**From the first ask, do only database work.**
Asking `step` for a connection, transaction, EF Core context, sequence number or enqueue starts the transaction at the provider's default isolation level.
From that call on, a `ctx` call that acts on the job throws `InvalidOperationException`.
The rule applies even in a helper and even if opening fails.
PostgreSQL and SQL Server await a free pooled connection without tying up a thread.
SQLite executes database work synchronously even through its async APIs.
If you use EF Core, **ask for the context first**, as shown below.

Pass the transaction to every command.
Only writes on that transaction commit with the step.
When the body throws, Acta rolls back.
A crash leaves both the write and the success record or neither.
A step that never asks for the database opens no transaction of its own.

**Store a start when you need one.**
`recordStart: true` and `atMostOnce: true` each commit a `pending` start before the body runs.
Success updates that row on the transaction that holds the body's writes.
A rollback leaves the start in place.
With `recordStart` alone a retry can run the body again.
With `atMostOnce`, Acta records a known failure after rollback, on a separate connection.
If the start is still pending on re-entry, Acta interrupts the [at-most-once step](#at-most-once-steps) without running the body again.

**Await all work before returning.**
Acta runs database calls on `step` in the order they join its queue, including acquisition, `step.EnqueueAsync` and `step.NextSequenceAsync` for a [sequence number](#sequence-numbers).
An enqueue takes its place before it builds the request, and takes a copy of the batch and the tags before it returns its task.
The options builder runs at the call site, even when the write has to wait.
For example, `await Task.WhenAll(step.EnqueueAsync(a), step.EnqueueAsync(b))` submits both and runs them in order.
When the body finishes, Acta closes the queue and waits for every call that joined it, even one still building a request in a helper whose task the body discarded.
A helper that first calls the step after the body returns gets `ObjectDisposedException`.
An options builder or interceptor inside a step call must not call back into the same step, since that would wait for itself.
Run application commands, EF operations and saves one at a time and await them yourself.
Acta cannot wait for arbitrary tasks or detect every failure of commands you run directly.

**Let an exception leave the body to roll back.**
If you catch a failed call and return, Acta commits what the transaction still holds with the step's result.
For example, if you take an invoice number and then catch an enqueue Acta refused, the number stays taken.
A statement that the database failed leaves less: PostgreSQL aborts the transaction, so the commit fails and the attempt with it, unless the body rolled back to a savepoint of its own, as EF Core does for a failed save.
SQL Server and SQLite undo the failed statement alone, and an error that ends the whole transaction on SQL Server, as a deadlock does, fails the step for good.
Calls already in the queue still run unless cancelled.

**Enqueue on the same transaction.**
A new job becomes visible at commit, and Acta then tries to wake a worker.
A deduplicated enqueue can return a job that already exists.

```csharp
var invoiceId = await ctx.RunStepAsync("create-invoice", async step =>
{
    var connection = await step.GetDbConnectionAsync();
    var transaction = await step.GetDbTransactionAsync();
    // RETURNING is PostgreSQL and SQLite syntax.
    var id = await connection.ExecuteScalarAsync<long>(
        "INSERT INTO invoices (order_id, total) VALUES (@orderId, @total) RETURNING id",
        new { orderId = order.Id, total = order.Total }, transaction);
    await step.EnqueueAsync(new SendInvoice(id));
    return id;
});
```

Pass the input or generated call to `step.EnqueueAsync` with an optional options builder, or pass a ready request with its options already set.
To change a request use `await step.EnqueueAsync(request with { IdempotencyKey = key });`.
Await the key before configuring the enqueue, since an async options builder can return before it has set the key ([ACTA0165](./diagnostics.md#acta0165)).

A lone `step => step.EnqueueAsync(input)` returns a receipt, so Acta stores it even if the handler ignores it.
When nothing needs the receipt, return nothing.

```csharp
await ctx.RunStepAsync("send", async step =>
{
    var key = await GetKeyAsync(ct);
    await step.EnqueueAsync(input, o => o.IdempotencyKey(key));
});
```

From the first ask, `jobs.EnqueueAsync` without the step's transaction throws `InvalidOperationException`.
An enqueue before that ask can commit on its own and survive a rollback.
A call on a [peer ledger](#peer-ledgers) follows the same rule: `jobs.For("analytics").EnqueueAsync(new Rebuild(orderId))` throws there, and `jobs.For("analytics").EnqueueAsync(transaction, new Rebuild(orderId))` on the step's transaction commits with the step.
Hand a peer the step's transaction only when its ledger is in this job's database: the call is not checked and runs where the transaction is.
Acta also refuses `jobs.CallAsync`, `jobs.Schedules.TriggerAsync`, `AddToActaOutboxAsync` and a job for a `UseActaOutbox()` context from that ask on.
An enqueue that another database stores goes before or after the step, in a step of its own under that step's idempotency key:

```csharp
await ctx.RunStepAsync("notify-analytics", async s =>
{
    await jobs.For("analytics").EnqueueAsync(new Rebuild(orderId), o => o.IdempotencyKey(s.IdempotencyKey));
});
```

`jobs.EnqueueAsync(transaction, input)`, `jobs.EnqueueJobsAsync(transaction, requests)` and `jobs.Sequences.NextAsync(transaction, name)` join that queue only when called on the step's transaction in the body's async flow.
Both the attempt's token and a token you give the call apply when its turn starts and while the command runs.
Keep that flow and await every helper.
A job that stands apart from the step is enqueued before or after it, as a child with `ctx.EnqueueChildAsync`, or with `jobs.EnqueueAsync` under an idempotency key, since the handler can run more than once.

| Where the line is written | The line | When a new job becomes visible |
|---|---|---|
| On the step's transaction | `await step.EnqueueAsync(new SendInvoice(id));` | Only if the step commits |
| On the step's transaction, several jobs | `await jobs.EnqueueJobsAsync(await step.GetDbTransactionAsync(), requests);` | Only if the step commits |
| On the step's transaction, EF Core | `db.Enqueue(order, o => new SendInvoice(o.Id));` | `SaveChangesAsync` writes the job and commit makes it visible |
| In a handler, after the step | `await ctx.EnqueueChildAsync("send-invoice", new SendInvoice(id));` | Once per name, as a child of the running job |
| On a transaction of the application's own | `await jobs.EnqueueAsync(transaction, new SendInvoice(id));` | When that transaction commits |
| Outside a handler | `await jobs.EnqueueAsync(new SendInvoice(id));` | At once |

`step.EnqueueAsync` returns an `EnqueueJobResponse`.
It can be passed to job lookups, but enqueuing a job this way does not make it a child.
With Acta's JSON serializer a replay returns the original `Action` and the UUID of `JobRef`, with `JobId` set to 0 and `JobRef.Ledger` null.
The [bare ref](#three-identities) still identifies the job on its ledger.
For a peer, store the ledger name separately and use `jobs.For(ledger).GetStatusAsync(receipt.JobRef)`.
Acta supplies JSON metadata for `EnqueueJobResponse` and `EnqueueJobsResponse` even with reflection off.

**Using EF Core**

Install `Acta.EntityFrameworkCore` and import its namespace.
Ask for the context before the connection, transaction, sequence number or enqueue.
The first context opens its own connection, so its credentials and Npgsql data source mappings, including enums and NodaTime, apply without extra step configuration.
Asking for the first context after the step opened the ledger's connection throws `InvalidOperationException`.

```csharp
var orderId = await ctx.RunStepAsync("place-order", async step =>
{
    var db = await step.GetDbContextAsync<ShopDb>();
    var order = new Order { CustomerId = input.CustomerId, Total = input.Total };
    db.Orders.Add(order);
    db.Enqueue(order, o => new SendInvoice(o.Id));
    await db.SaveChangesAsync(ct);
    return order.Id;
});
```

`await step.GetDbContextAsync<ShopDb>()` makes a context for this run of the body from the options `ShopDb` is registered with, and a second call returns the same one.
The context is on the step's transaction from that line: everything the body runs through it is inside the transaction, a query, a save, `ExecuteUpdateAsync`, `ExecuteDeleteAsync`, SQL of the body's own and a locking read among them.
The order, the staged job and the step's record are stored together or not at all.

- **Register the context with `UseActa()`**, as `db.Enqueue` asks, by `AddDbContext`, `AddDbContextPool` or `AddDbContextFactory`.
  The step makes a new context for each run of the body, also where the context is registered with `AddDbContextPool`, and that context does not retry on its own: the job's retry runs the step again.
- **The context is for the ledger's database.**
  Acta compares the data source and database name from the context's connection string with those from the ledger's.
  Matching names cannot tell you where an alias or proxy will send you.
- **Save before returning.**
  Use `await db.SaveChangesAsync(ct)` when staging jobs with `db.Enqueue`.
  A synchronous `db.SaveChanges()` works for changes without staged jobs.
  Unsaved changes or staged jobs fail the step with `StepFailedException`.
  Both save methods refuse `acceptAllChangesOnSuccess: false`.
  If you catch a failed or cancelled save and return with nothing left unsaved, earlier writes commit.
- **Return a finished value.**
  Materialize a query with `await query.ToListAsync(ct)` before returning.
  Acta checks for unsaved work before serializing the result, so keep getters and converters free of side effects.
  A deferred query could reach a disposed context on the first call where a replay gets a list.
- **From the first ask, write through the step's contexts.**
  A job staged there with `Enqueue` on another context registered with `UseActa()` throws: a later save would store it apart from the step, and a replay of the recorded step would skip it.
  A save there on another context registered with `UseActa()`, the handler's injected one among them, throws, and so does an `ExecuteUpdateAsync`, `ExecuteDeleteAsync` or `ExecuteSqlAsync` on it: each would commit outside the step's transaction.
  A read through such a context is allowed, and runs outside the transaction.
  Acta cannot tell a query that writes from a read, so SQL of the body's own that writes and answers rows is not caught there.
  From that ask a `UseActaOutbox()` context refuses both staging a job and saving a staged job, whether the save is synchronous or asynchronous.
  Stage it before or after the step, in a step of its own under that step's idempotency key.
  Other writes through that context go to its own database and are not watched.
- **The step begins the transaction and disposes its contexts.**
  `Database.BeginTransactionAsync()` on a step's context throws, since the context is in the step's transaction already.
  Leave the context on its transaction and never dispose the context, connection or transaction yourself.
  [ACTA0164](./diagnostics.md#acta0164) flags a direct `using` on these resources.
- **A plain command beside a context asks the step too.**
  `await step.GetDbConnectionAsync()` and `await step.GetDbTransactionAsync()` answer the connection and the transaction the context is on, so the command and the context's saves commit together.
  Ask for the context first, so the transaction is on its connection:

  ```csharp
  await ctx.RunStepAsync("number-invoice", async step =>
  {
      var db = await step.GetDbContextAsync<ShopDb>();
      var number = await step.NextSequenceAsync("invoice");
      var connection = await step.GetDbConnectionAsync();
      var transaction = await step.GetDbTransactionAsync();
      await connection.ExecuteAsync("UPDATE counters SET last = @number", new { number }, transaction);
      db.Invoices.Add(new Invoice { Number = number });
      await db.SaveChangesAsync(ct);
  });
  ```
- **Additional context types join the first context's transaction.**
  The first connection must support all the required type mappings and permissions.

Here the save writes the staged label job.
The first enqueue of the invoice under its key inserts the job, and the second, shown to make the match visible, returns its ref with `Action` set to `Deduplicated`.
On replay the handler gets that second receipt without staging, saving or enqueueing again.
Only the job started after the step is a child.

```csharp
var receipt = await ctx.RunStepAsync("pack-order", async step =>
{
    var db = await step.GetDbContextAsync<ShopDb>();
    db.Enqueue(new PrintLabel(orderId));
    await db.SaveChangesAsync(ct);
    var request = jobs.CreateRequest(new SendInvoice(orderId),
        o => o.IdempotencyKey(step.IdempotencyKey));
    await step.EnqueueAsync(request);
    return await step.EnqueueAsync(request);
});
await ctx.EnqueueChildAsync("track-invoice", new TrackInvoice(receipt.JobRef));
```

**Rules for the body**

- **Call `ctx` before the first database ask or after the step.**
  From the first ask every `ctx` call that acts on the job throws `InvalidOperationException` before it checks its arguments.
  This includes a wait, a variable, a note, a child, a lock and another step.
  The context's properties, `ctx.JobRef` and `ctx.CancellationToken` among them, stay readable.
- **A refused call throws `InvalidOperationException` at the call site.**
  Catch it and the body can go on without that write.
  If it escapes the handler, the usual retry policy applies.
- **Acta ends the transaction.**
  A body that commits, rolls back or disposes it fails the step with `StepFailedException`.
  A write the body committed itself stays, with no record beside it.
- **An outside call goes above the first ask and carries the key.**
  The transaction covers the ledger's database and nothing else, and the body can run more than once.
  Call a provider before the body's first ask, with `step.IdempotencyKey`.
  Until that ask the step holds no connection and no transaction, however long the call takes.
  The attempt's execution timeout covers the call as it covers the whole handler: five minutes unless the job sets `ExecutionTimeout`.

  ```csharp
  await ctx.RunStepAsync("pay-order", async step =>
  {
      var receipt = await payments.ChargeAsync(input.Total, step.IdempotencyKey, ct);
      var db = await step.GetDbContextAsync<ShopDb>();
      var order = await db.Orders.SingleAsync(o => o.Id == input.OrderId, ct);
      order.PaidAt = receipt.At;
      await db.SaveChangesAsync(ct);
  });
  ```

  If the call needs a value from the database, read it before the ask through the handler's own context.
  That read is outside the transaction.
  Read the row again on the step's context before writing from it.
- **Keep the transaction short.**
  The transaction can keep locks until it ends.
  On PostgreSQL a long transaction can keep vacuum from removing old row versions, depending on its snapshot and what it has done.
  On SQLite it holds the database's one write lock, so every other write to that database, Acta's own included, waits for the commit.
  The step waits for that lock outside the queue Acta uses for other writes, including a step's record when its body asks for no transaction.
  When hundreds of bodies ask for the database in one second, each can wait seconds.
- **A child is enqueued after the step.**
  An enqueue on the step's transaction that names the running job as its parent is refused; `ctx.EnqueueChildAsync` after the step starts the child once.
- **A commit that fails ends the attempt.**
  When the commit itself throws, the client cannot tell whether it landed.
  `RunStepAsync` throws `OutcomeUnknownException`.
  Even if the handler catches it, every later job operation on `ctx` in that attempt throws it again.
  A surrounding step or get-or-set factory that catches the exception and returns cannot record success.
  An enclosing at-most-once step can instead be interrupted.
  If another attempt reaches the step, it replays a stored success.
  If the commit did not land, it runs the body again unless `atMostOnce` left a pending start.
  In that case the step is interrupted.

`ctx.ResetStateAsync` deletes the step's record as it deletes every step's, so the step runs again after a reset while its earlier write stays.

Runnable versions: [`learn/200-durable-execution/227-database-step`](../learn/200-durable-execution/227-database-step/) with plain commands, and [`learn/200-durable-execution/228-database-step-ef-core`](../learn/200-durable-execution/228-database-step-ef-core/) with EF Core.

#### Sequence numbers

`jobs.Sequences` keeps named counters in the ledger's database, for numbers your application gives out: an invoice's, an order's.
The first take of a name answers 1, and each later one the next number.
Take the number on the transaction that stores its row.
A rollback gives the number back.
For a series without gaps, every committed take must have its row, since a commit that leaves a number unused keeps it just the same.

```csharp
// In a handler: on the step's transaction.
var number = await ctx.RunStepAsync("number-invoice", async step =>
{
    var next = await step.NextSequenceAsync("invoice");
    var connection = await step.GetDbConnectionAsync();
    var transaction = await step.GetDbTransactionAsync();
    await InsertInvoiceAsync(connection, transaction, next, order, ct);
    return next;
});

// Anywhere else: on a transaction of your own, beside a write or an enqueue.
var onYourTransaction = await jobs.Sequences.NextAsync(transaction, "invoice", ct);

// On an EF Core context registered with UseActa(), once Database.BeginTransactionAsync has begun its transaction.
var onTheContext = await db.NextSequenceAsync("invoice", ct);

// With no transaction: unique and rising, with a gap where the number goes unused.
var withAGap = await jobs.Sequences.NextAsync("invoice", ct);
```

- **In a handler, take the number with `await step.NextSequenceAsync(name)` and return it from the body.**
  A replay then answers the recorded number.
  A take on its own runs again on every entry and takes another number.
  From the first database ask a take off the step's transaction is refused.
- **A number is final at the commit.**
  One taken in a transaction that rolls back is given out again, so print it or send it only after the commit.
- **After a failure, roll the whole transaction back.**
  A rollback to a savepoint set after the take keeps the number, and a commit then leaves a gap.
  EF Core makes such a savepoint for each save inside a transaction of yours, so do not catch a failed save and commit.
- **Takes of one name wait for each other until the commit.**
  Take the number late, keep what follows it short, and take several sequences in one order everywhere, or two transactions can deadlock.
  Takes of different names do not wait for each other, with two exceptions: SQLite has one writer, and on SQL Server the first take of a name in a `SERIALIZABLE` transaction can hold up the first take of a name beside it.
- **A take can fail with a serialization error or as a deadlock victim**, and then your code runs the whole transaction again; Acta does not repeat a transaction of yours.
  It happens to a transaction above read committed that meets another take (PostgreSQL's repeatable read, SQL Server's snapshot), and to any on CockroachDB or YugabyteDB.
  Let the error leave the step so a retry can run the whole body again.
  With `atMostOnce` a known failure ends the step for good.
- **A sequence is named as a lane is**, in up to 64 characters: lowercase segments joined by dots, with `sys`, `sys.` and `locks_fence_seq` reserved, so `Invoice` and `invoice` are one counter.
  It belongs to the ledger, not to a namespace, and what has a series of its own goes into the name: `$"invoice.{year}"`.
  Applications that share a ledger share its counters, so two that each want a series of their own begin the name with their own: `shop.invoice.2026`.
- **A series you already have goes on from its last number.**
  `await jobs.Sequences.EnsureAsync("invoice", atLeast: 104283)` sets a floor of 104283 outside the step.
  The next take returns 104284 if the sequence was no higher and nobody took a number first.
  A sequence that stands higher is left alone and none is ever lowered, so the line can run every time the application starts; it answers the number the sequence stands at.
- **A read takes nothing, so a number read is no number to give out.**
  `await jobs.Sequences.GetCurrentAsync("invoice")` answers the last number the sequence gave out, or the number `EnsureAsync` stored it at, and null when it does not exist.
  `await jobs.Sequences.ListAsync(new ListSequencesQuery(NamePrefix: "invoice."))` answers the sequences whose names start that way, by name, one page at a time.
  Another take can come first, so neither the number read nor the one after it is yours until a take answers it.
  Both reads and `EnsureAsync` are refused from a step's first database ask.
- **The floor and the two reads are also verbs of the [CLI](./operator-guide.md#built-in-control-cli)**, `ensure`, `get` and `list`: `<app> jobs sequence ensure invoice --at-least 104283`.
- **In tests a sequence makes unique values.**
  Tests that share one schema get numbers that differ across the whole run, and a test host on its default throwaway schema starts at 1 again.

Runnable version: [`learn/200-durable-execution/229-sequence-numbers`](../learn/200-durable-execution/229-sequence-numbers/).

#### Continuing as a new job

A job that records steps without end reads all of them on every run after the first.
End it and go on in a new job.
As the handler's last line, enqueue the next job on the step's transaction.

```csharp
await ctx.RunStepAsync("continue", async step =>
{
    await step.EnqueueAsync(new FollowAccount(input.AccountId, cursor),
        o => o.IdempotencyKey($"follow-account:{input.AccountId}:{cursor}"));
});
```

The enqueue and the step's record are one transaction, so a retry finds both or neither, and the next job is enqueued once.

- **The key is a new one.**
  The first job holds its own key as long as it exists, and an enqueue under that key is answered by the first job.
- **The enqueue names no parent.**
  The next job is a root job, with the input, the tenant and the correlation key this enqueue gives it.
- **The next job can start before the first one ends.**
  A worker is woken once the step commits, and the first job's completion is a later write.
  Two jobs that must not overlap share a `ConcurrencyKey`.
- **The step is the last line.**
  What follows it can still fail the first job, and its retry then runs beside the next job.
- **A caller that waits on the first job sees the first job end.**
  Its outcome says nothing of the next one.

#### A late write to a table of your own

A key stops a write from landing twice.
It does not stop an old write from landing after a newer one.
A worker that freezes inside a lock loses its lease, the next holder writes, and then the first worker's write arrives and puts the old value back.
A lock, a lane and a concurrency key decide who runs; none of them can stop a write that is already on its way.
The table has to refuse it.

`RunWithLockAsync` hands its action the lock, `held => ...`, and `held.FencingToken` is a number that grows from one holder to the next.
Keep it in the row, in a column such as `fence bigint NOT NULL DEFAULT 0`, and write only while no newer holder has:

```csharp
await ctx.RunWithLockAsync($"product:{id}", async held =>
{
    var rows = await db.ExecuteAsync(
        "UPDATE products SET price = @price, fence = @fence WHERE id = @id AND fence <= @fence",
        new { id, price, fence = held.FencingToken });
    if (rows == 0)
        throw new InvalidOperationException("A newer holder of the lock wrote this product.");
});
```

- **The check is yours.**
  Every write the lock protects needs the `WHERE`, and Acta cannot see one that lacks it.
  Acta checks its own writes, steps, variables and child jobs among them, by itself.
- **It works in any database,** Acta's or another.
  An outside API can refuse a late write only when it takes a version of its own, such as `If-Match`.
- **Throw when no row changed.**
  The attempt that froze is already over, so nothing is lost, and one that still holds its job retries and takes a new number.
- **In a lane or under a concurrency key, take the lock around the write as well.**
  Neither has a number to give, and `ctx.ExecutionNumber` counts one job's attempts, so it does not order two jobs.
- **Compare the number, and use it only inside the action.**
  It is the ledger's count of locks taken, so a later holder's number is larger, numbers are skipped, and no clock is in it; [its limits](./known-limitations.md#execution-model) are few.

#### At-most-once steps

For a side effect where running twice is worse than not running (charging a card, sending an email with no idempotency key):

```csharp
try
{
    await ctx.RunStepAsync("charge-card", step => ChargeCardAsync(ct), atMostOnce: true);
}
catch (StepInterruptedException)
{
    // Ran zero or one times: ask the payment provider by a key derived from durable inputs, then decide.
    await ctx.AlertAsync("Charge interrupted", "Reconcile charge for ...", AlertSeverity.Warning);
}
```

If the worker dies after the step's start is recorded but before its outcome, the step becomes `Interrupted` and `RunStepAsync` throws `StepInterruptedException`: the body ran zero or one times, and Acta cannot tell which.
Reconcile against the external system; never assume the effect happened.
Uncaught, the exception fails the job terminally (`step-interrupted`).

A body that throws leaves the step `Failed`, and `RunStepAsync` throws `StepFailedException` then and on every replay without running the body; catch it where the job can go on.
Uncaught, it fails the job at once instead of retrying it, since every retry would throw again.
Restarting the job runs the step again.
Before the first database ask, a body can end the job with `ctx.FailAsync` or `ctx.CancelAsync`.
That leaves its step `Failed` with the same reason, and a restart runs it again.

A body that cannot know whether its effect happened, such as a capture that timed out after the request left, throws `OutcomeUnknownException` instead of failing or ending the job.
The step then ends as a crash ends it: it stays started, `RunStepAsync` throws `StepInterruptedException`, and neither a retry nor a restart runs the body again, so an operator restart cannot charge twice.

```csharp
await ctx.RunStepAsync("charge-card", async step =>
{
    try
    {
        await payments.CaptureAsync(orderId, ct);
    }
    catch (TimeoutException ex)
    {
        throw new OutcomeUnknownException("The capture timed out after the request left.", ex);
    }
}, atMostOnce: true);
```

Acta looks for `OutcomeUnknownException` in all that the body throws: the exception itself, an inner exception at any depth, and every exception an `AggregateException` holds.
So the step also stays started when a client wraps the unknown outcome in an error of its own, or when an ordinary failure stands beside it.
The `StepInterruptedException` of an at-most-once step inside the body counts the same way.
A cancellation of the attempt that comes out of the body is not searched: it ends the attempt, and the step stays started as after any lost attempt.
What the body does not throw is not seen: an awaited `Task.WhenAll` throws only the first fault, so give each such effect a step of its own.
An unknown outcome that shared state throws again in another job, as an open circuit breaker does with the exception that opened it, leaves that job's step started too, and that job reconciles as after a crash.

A wait, sleep, reschedule, pause, or child wait inside an at-most-once body throws `InvalidOperationException` at the call, before it writes anything: the resume would replay the job from the top and run the body again.
Move the wait out of the step.

In a permanent job, catch the exception and prefer a per-period step name (`$"charge-{period}"`): an uncaught interruption stops the whole schedule.
Each period's step row stays as long as the job, so at a high cadence run the charge in a job per occurrence, as above.

### Job attribute placement

`[Job]` is valid only on executable handler methods.
The method owns the durable job identity; types provide organization, DI, and interface contracts.
The declaration below is trimmed to its placement and name; the policy knobs (`MaxAttempts`, `ConcurrencyLimit`, `RateLimit`, `Lane`, `Priority`, and the rest) are documented on `JobAttribute` itself.

```csharp
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class JobAttribute : Attribute
{
    public JobAttribute(string name)
    {
        Name = name;
    }

    public string Name { get; }
}
```

Do not place `[Job]` on:

* Handler classes.
* Request DTOs.
* Marker interfaces.
* Base classes.
* Module classes.

### Handler shapes

Instance handlers resolve through DI, so constructor-injected dependencies are available without any marker interface.
A static method handler covers the tiny pure case.

```csharp
public static class MathJobs
{
    [Job("add-numbers")]
    public static AddNumbersResult Run(AddNumbers input)
        => new(input.Left + input.Right);
}
```

The method name is not the durable job identity; the `[Job]` name is.
Two methods with the same `[Job]` name represent the same identity and cannot both exist in the same manifest.

Instance handler with dependencies:

```csharp
public sealed class SendReceiptJob
{
    private readonly IEmailSender _emailSender;

    public SendReceiptJob(IEmailSender emailSender)
    {
        _emailSender = emailSender;
    }

    [Job("send-receipt")]
    public async ValueTask<ReceiptResult> Handle(
        SendReceipt request,
        JobContext ctx,
        CancellationToken ct)
    {
        await _emailSender.SendAsync(request.Email, ct);
        return new ReceiptResult(Sent: true);
    }
}
```

* `[Job]` goes on the handler method.
* Constructor injection is the dependency mechanism; instance handlers resolve through DI.
* `JobContext` and `CancellationToken` are optional parameters (see the method matrix below).
* Every parameter is by value and each framework parameter appears at most once; `ref`, `out`, `in`, `ref readonly`, or a second `JobContext` or `CancellationToken` is ACTA0103.

### Pipeline behaviors

Behaviors wrap every handler invocation with cross-cutting concerns such as a logging scope, validation, or metrics.
The first registered is outermost:

```csharp
services.AddActa(jobs =>
{
    jobs.AddPipelineBehavior<LoggingBehavior>();
    jobs.AddPipelineBehavior<ValidationBehavior>();
});

public sealed class LoggingBehavior(ILogger<LoggingBehavior> log) : IJobPipelineBehavior
{
    public async ValueTask<JobHandlerOutput> InvokeAsync(
        object request, JobContext ctx, JobBehaviorDelegate next, CancellationToken ct)
    {
        using (log.BeginScope("Tenant {TenantName}", ctx.TenantName))
        {
            return await next();
        }
    }
}
```

- A behavior is scoped to the attempt by default and can take the scoped `JobContext`; a stateless one may register as a singleton.
- `next` may be called at most once.
  Skipping it short-circuits the handler, and the behavior then returns the output itself.
- Exceptions must propagate; a behavior never turns a failure into a success.
  A wait, a sleep, a reschedule and a pause come through `next()` as a `JobControlException`: let it through as it is, because wrapped in another exception it fails the job at once, with no retry.
- Behaviors run again on every attempt, so irreversible effects belong in the handler under durable state.

### Method handler shapes

The canonical shapes:

```csharp
[Job("add-numbers")]
public static AddNumbersResult Run(AddNumbers input);

[Job("send-email")]
public Task Handle(SendEmail input, CancellationToken ct);

[Job("resize-image")]
public Task<ResizeImageResult> Handle(ResizeImage input, CancellationToken ct);

[Job("parent-job")]
public Task<ParentResult> Handle(
    ParentRequest input,
    JobContext ctx,
    CancellationToken ct);
```

#### Supported matrix

Return forms:

```text
void
Task
ValueTask
TResult
Task<TResult>
ValueTask<TResult>
```

Parameter forms:

```text
(TIn)
(TIn, CancellationToken)
(TIn, JobContext)
(TIn, JobContext, CancellationToken)
```

The illegal shapes are synchronous handlers with `JobContext`, with or without `CancellationToken`:

```csharp
void Handle(TIn input, JobContext ctx);
TResult Handle(TIn input, JobContext ctx, CancellationToken ct);
```

`JobContext` implies durable operations (steps, signals, durable timers, variables, child jobs), which are asynchronous, so context-aware handlers must return `Task`, `Task<TResult>`, `ValueTask`, or `ValueTask<TResult>`.

`async void` is never valid.
`ValueTask` and `ValueTask<T>` are valid; generated invokers must await them exactly once.

### Strict parameter order

Only these orderings are valid:

```csharp
Handle(TIn request)
Handle(TIn request, CancellationToken ct)
Handle(TIn request, JobContext ctx)
Handle(TIn request, JobContext ctx, CancellationToken ct)
```

Invalid:

```csharp
Handle(JobContext ctx, TIn request, CancellationToken ct)
Handle(TIn request, CancellationToken ct, JobContext ctx)
Handle(TIn request, CancellationToken ct, HttpClient http)
```

A handler with no input drops the request parameter and keeps the rest of the order, so `Handle(CancellationToken ct)`, `Handle(JobContext ctx)` and `Handle(JobContext ctx, CancellationToken ct)` are the payload-less shapes; see [Payload-less jobs](#payload-less-jobs).
A handler may instead take several input parameters before the rest, `Handle(Guid invoiceId, string recipient, CancellationToken ct)`; see [Handlers with several input parameters](#handlers-with-several-input-parameters).

Constructor injection is the dependency-resolution mechanism.
The signature carries only the input, optional `JobContext`, and optional `CancellationToken`.

### Input type

Every job has exactly one input type: `TIn`, or the record the generator emits for a handler taking several input parameters.

Allowed:

* Records, classes, and structs.
* `string`.
* Primitive numeric types.
* `Guid`.
* `DateTime`.
* `DateTimeOffset`.
* `TimeSpan`.
* Enums.
* `byte[]`.
* `ReadOnlyMemory<byte>`.

Forbidden:

* `CancellationToken`.
* `JobContext`.
* `IServiceProvider`.
* `Task`.
* `ValueTask`.
* `void`.
* Ref-like types such as `Span<T>` and `ref struct`.

### Payload-less jobs

The input parameter is optional.
A job with no logical input omits it:

```csharp
[Job("nightly-cleanup")] public Task Handle(CancellationToken ct) => ...
[Job("reconcile")]       public Task Handle(JobContext ctx, CancellationToken ct) => ...
[Job("tick")]            public void Handle() { }
```

Dropping the input adds the parameter forms `()`, `(CancellationToken)`, `(JobContext)` and `(JobContext, CancellationToken)`, with the same return forms.
A recurring or scheduled job with no meaningful input is the common case.

The descriptor's input type is the framework `NoInput` sentinel (`Acta.NoInput`), never written by handler authors, so the one-input invariant holds.
The format is `JobPayloadFormat.None`: nothing is serialized.

A named, parameterless, data-less record stays valid as a self-documenting carrier (e.g. to share one input type across handlers):

```csharp
public sealed record NightlyCleanup;

[Job("nightly-cleanup")]
public Task Handle(NightlyCleanup request, CancellationToken ct) => ...
```

Such a record (no fields, no settable properties, no required members) also maps to `JobPayloadFormat.None`; the runtime fabricates `new TIn()` at dispatch.

### Handlers with several input parameters

The parameters before `JobContext` and `CancellationToken` are the input.
Two or more become one record the generator nests in the manifest beside the job's call:

```csharp
[Job("send-invoice")]
public Task<Receipt> Send(Guid invoiceId, string recipient, CancellationToken ct) => ...

// generated: public sealed record SendInvoiceArgs(Guid invoiceId, string recipient), nested in BillingJobs
JobHandle<Receipt> job = await jobs.EnqueueAsync(BillingJobs.SendInvoice(invoiceId, "billing@example.com"));
```

- The record is the job's `TIn`, stored as JSON: `{"invoiceId":"…","recipient":"billing@example.com"}`.
  The parameter names are its contract fields, so renaming one is a contract change; see [contract evolution](#contract-evolution).
- Under Native AOT, the generator emits an AOT-safe `Utf8JsonReader`/`Utf8JsonWriter` converter for the generated argument record and exposes each parameter type for startup AOT metadata validation, so register the parameter types (not the generated record) on your `JsonSerializerContext`.
- An interface parameter other than a collection such as `IReadOnlyList<T>` is rejected (ACTA0103): it reads as a dependency, and dependencies come from the constructor.
- Such a handler cannot carry `[Schedule]` (ACTA0123), since a scheduled job, permanent or per-occurrence, seeds its input from a parameterless constructor the record lacks.

### Input payload format inference

Default input serializer is selected from the CLR shape of `TIn`.

| `TIn`                              | Default format |
| ---------------------------------- | -------------- |
| parameterless data-less record     | `none`         |
| `byte[]`, `ReadOnlyMemory<byte>`   | `bytes`        |
| everything else, scalars included  | `json`         |

A scalar travels as its JSON value: `"hello"`, `42`, `true`.
JSON has no NaN or Infinity, so serializing either throws at enqueue.
Under reflection-free Native AOT, Acta supplies the metadata for the standard scalars; every other input or result type, an enum included, goes in the context passed to `UseJsonPayloads`, enums with `UseStringEnumConverter = true`.
A host that starts without reflection checks every job's JSON input and result type and refuses to start, naming each one the context lacks; step, variable and signal types are checked when first used.
A step whose result type the serializer has no metadata for is refused before its body runs, and a get-or-set variable before its factory.
[ACTA0163](./diagnostics.md#acta0163) checks job inputs and results, step results and get-or-set variables, including their array elements and generic arguments.
An `object` or `dynamic` there reads back by default as a `JsonElement`.
One that is a tuple, or is written with one as `List<(long, string)>` is, does not build either, and neither does a job whose input or result is: a tuple's items are fields, which by default are not stored, so `(invoice.Id, invoice.Number)` would come back as `(0, null)`; return a record.
Declare the type the value has, or `JsonElement` for JSON of any shape.
A `JobHandle` cannot be read back at all, so a step whose body is a lone enqueue (`step => jobs.EnqueueAsync(...)`) does not build either: await the call in a body that returns nothing, or return the handle's `JobRef`.

Acta stores JSON compact and with only the escapes JSON requires, so `Vončina's <b>` is stored as written and an operator view shows it that way.
The `Encoder` and `WriteIndented` of the options or context you give Acta's JSON serializer do not apply to stored bytes: escaping and indentation are Acta's, and naming, converters and what is left out stay your options'. .NET writes a character outside the basic plane, an emoji for one, as its escape pair.
A payload a client sends over HTTP or the CLI is stored as sent.

Explicit knobs override inference: `Format = "..."` on `[Job]` sets input and result formats together; `InputFormat = "..."` and `ResultFormat = "..."` set one side.
`Format` is mutually exclusive with the per-side knobs; `ResultFormat` on a no-result handler is rejected (`ACTA0132`).

Built-in formats:

```text
none
json
bytes
```

Custom formats use `[JobPayloadFormatDeclarationAttribute(id, name)]`.
Custom format IDs live in the consumer range `128–255`.
Keep kebab-case names in an app-local `const string` class so handlers read clean (`[Job(Format = PayloadFormats.JsonGzip)]`) and serializers reuse the same constant.
That class is ordinary source, not generated: the generator reads the constant value while building the descriptor, so it must exist in the compilation it sees.
A format name matching neither a built-in nor a declared custom is rejected (`ACTA0132`).

### Result format inference

Same rules as input, applied to `TResult`.

| `TResult`                          | Default format |
| ---------------------------------- | -------------- |
| `byte[]`, `ReadOnlyMemory<byte>`   | `bytes`        |
| everything else, scalars included  | `json`         |

A parameterless data-less record as `TResult` carries no information; it collapses to no durable result, the same as a void return.

### Result persistence

No durable result:

```text
void
Task
ValueTask
```

Durable result:

```text
TResult
Task<TResult>
ValueTask<TResult>
```

A job stores at most one result, on its `jobs_state` row, written by a successful completion: a one-shot job's terminal success, or a permanent job's successful occurrence, which replaces the previous one.
Every claim and every restart clears it, so while an attempt runs the job has no result, and a failed occurrence of a permanent job leaves none.
A handler that wants more history keeps it itself, in a variable, its own table, or object storage.

Null stores nothing: a handler that returns `null` from a declared result type succeeds with no result, as a handler that declares none does, and `null` is never persisted.
Declare a result that may be absent as optional, `Task<Customer?>` or `Task<int?>`, and read it with `TryGetResultAsync` or an outcome's `TryGetValue`; the generated call and the typed reads stay `Customer` and `int`.
A result larger than `Advanced.MaxInlinePayloadBytes` is stored all the same, since its handler has already run, and the worker logs a warning that names the job.
Only a result past the result ceiling, 16 MiB or the cap where a host set it higher, fails the job for good.

Failed, cancelled, or abandoned attempts store no result (timeouts record failed with reason `execution-timeout`).
The job's `jobs_state` row stores current state; job events explain transitions.
Failure detail belongs in status and events, not in `TResult`.

A nullable annotation does not change the descriptor: both of these declare a durable `string` result.
The first says its handler may return `null`, which stores no result:

```csharp
Task<string?> Handle(Lookup request, CancellationToken ct);
Task<string> Handle(Lookup request, CancellationToken ct);
```

### Custom codecs

Any codec can carry a job's input and result: MessagePack, Protobuf, a compressed form, or an encrypted one.
Write one class that implements `IJobPayloadSerializer`, register it, and name its format on the job:

```csharp
[JobPayloadFormatDeclaration(140, "messagepack")]
public sealed class MessagePackPayloadSerializer : IJobPayloadSerializer
{
    public JobPayloadFormat Format { get; } = JobPayloadFormat.Custom(140, "messagepack");

    public JobPayload Serialize<T>(T value) => JobPayload.FromBytes(Format, MessagePackSerializer.Serialize(value));

    public T Deserialize<T>(JobPayload payload) => MessagePackSerializer.Deserialize<T>(payload.Data);
}

j.AddPayloadSerializer<MessagePackPayloadSerializer>();

[Job("resize-image", Format = "messagepack")]
public Task<Thumbnail> Handle(Photo photo, CancellationToken ct) => ...
```

- Register the codec in every process that enqueues the job, runs it, or reads its result.
- The format's id is stored with each payload.
  Never give it to another codec, and keep an old codec registered while jobs stored with it remain.
- To encrypt, serialize the value and encrypt the bytes in `Serialize`, and reverse both in `Deserialize` ([An encrypting codec](#an-encrypting-codec)).
- A signal raised with a `JobPayload` of your own keeps that payload's format.
  The typed `RaiseSignalAsync` sends JSON.
- Variables, progress, step results and structured notes are always JSON, and tags, keys and failure messages are plain text.
  Keep a secret out of them, or encrypt the value in the handler before you store it.

`learn/500-payloads/501-payload-formats` runs two custom codecs beside JSON and compares their stored sizes.

#### An encrypting codec

A codec that encrypts keeps a job's input and result unreadable wherever the row goes: the database, a backup, the dashboard and the SQL views hold only the encrypted bytes, and the keys never leave the application.
This one is AES-GCM over JSON:

```csharp
public interface IPayloadKeys
{
    byte CurrentId { get; }
    byte[] Get(byte id);
}

[JobPayloadFormatDeclaration(141, "encrypted-json")]
public sealed class EncryptedJsonSerializer(IPayloadKeys keys) : IJobPayloadSerializer
{
    private const int Nonce = 12, Tag = 16, Header = 1 + Nonce + Tag;

    public JobPayloadFormat Format { get; } = JobPayloadFormat.Custom(141, "encrypted-json");

    // Stored as: the key's id, the nonce, the tag, the encrypted JSON.
    public JobPayload Serialize<T>(T value)
    {
        var plain = JsonSerializer.SerializeToUtf8Bytes(value);
        var stored = new byte[Header + plain.Length];
        stored[0] = keys.CurrentId;
        RandomNumberGenerator.Fill(stored.AsSpan(1, Nonce));
        using var aes = new AesGcm(keys.Get(stored[0]), Tag);
        aes.Encrypt(stored.AsSpan(1, Nonce), plain, stored.AsSpan(Header), stored.AsSpan(1 + Nonce, Tag));
        return JobPayload.FromBytes(Format, stored);
    }

    public T Deserialize<T>(JobPayload payload)
    {
        var stored = payload.Data.Span;
        var plain = new byte[stored.Length - Header];
        using var aes = new AesGcm(keys.Get(stored[0]), Tag);
        aes.Decrypt(stored.Slice(1, Nonce), stored[Header..], stored.Slice(1 + Nonce, Tag), plain);
        return JsonSerializer.Deserialize<T>(plain)!;
    }
}

services.AddSingleton<IPayloadKeys, VaultPayloadKeys>();
j.AddPayloadSerializer<EncryptedJsonSerializer>();

[Job("charge-card", Format = "encrypted-json")]
public Task<Receipt> Handle(CardCharge charge, CancellationToken ct) => ...
```

- The first byte names the key, so after a rotation `CurrentId` moves on and a job stored under an older key is still read.
  Keep an old key for as long as jobs stored under it remain, which their retention decides.
- Each payload takes a nonce of its own, and the tag makes a changed or cut payload fail to decrypt: the handler does not run, and the attempt fails with `Input deserialization failed` in its reason.
- `IPayloadKeys` is a class of your own, registered in the container, that reads the keys from a vault or the host's secret store.
  Every process that enqueues the job, runs it or reads its result needs it.
- The codec is one instance for the whole process and is called from several threads at once, so it keeps no cipher between calls.
- Under Native AOT pass the type's `JsonTypeInfo` to both JSON calls.
- It covers the input and the result only: a secret in a step result, a variable, a signal value, a tag or a key is stored as written, so encrypt such a value in the handler before you store it.
- It stores other bytes each time it serializes the same value, and a deploy compares a job's default input by its stored bytes.
  A job whose input type has a parameterless constructor is stored with a default input, so in this format each deploy of an unchanged build reports the job as changed, writes its definition again and warns that it wrote changes at the same version, and a permanent job's stored input is written again as well.
  Give a job you enqueue an input type without that constructor, such as a positional record.
  A scheduled job needs the constructor, so give it `ResultFormat = "encrypted-json"` in place of `Format`: its input, built with `new T()`, stays JSON.

### Large payloads

Durable job instructions are stored inline, capped by `JobsOptions.Advanced.MaxInlinePayloadBytes` (1 MiB default).
Caller-controlled inline writes that exceed the cap (enqueue input, signal values, and handler variable and progress writes) throw `PayloadTooLargeException` and never reach storage.
A result is treated differently, because its body has already run and a retry would run it again.
A handler's or a step's result past the cap is stored, and the worker logs a warning that names the job, and the step where there is one, so a growing result shows up in the log before it becomes a failure.
The result ceiling is 16 MiB, or the cap where a host set it higher: a handler result past it fails the job for good, as an unserializable one does, and a step result past it, or one that cannot be serialized, throws `StepFailedException` from `RunStepAsync`, which fails the job for good when uncaught.
A step whose body returns `null` is recorded as succeeded with no result, and a replay answers `null` without running the body again.
A stored step result is read back on every later execution of its job, and a result passed on as a child's input or kept in a variable meets the cap as any other write a caller sends.

For large files, exports, media, archives, reports, or model inputs, store the bytes in file/blob/object storage and enqueue a reference (URI, checksum, size, content type).
The handler opens, verifies, processes, and returns a small durable result.
The job input is the durable pointer and verification contract, not the file.
See `learn/000-fundamentals/025-large-payload-reference`.

### Exception semantics

Every exception type Acta defines derives from `ActaException`, so one catch takes them all; argument checks, misuse such as a typed read of a value that was never stored, parse formats and cancellation throw .NET's own types.

Unhandled exceptions escape the handler and are captured as attempt failures.
The framework records the exception's `Message`, truncated to 512 characters, as the attempt's failure message, at the job's event recording level; retry policy decides whether the job retries or becomes terminal.
A job that ended Failed answers the message of its last attempt as `FailureMessage`, on `jobs.GetAsync(...)` and on the outcome of a caller's wait, whose `ThrowIfFailed()` puts it in the exception; it is null once retention has deleted the job's events.
Nothing redacts that message: it is shown on the read surface and sent to alert channels, so keep secrets and personal data out of exception messages.

`NotImplementedException`, `NotSupportedException`, an uncaught `StepFailedException`, a `HandlerActivationException` for a handler DI cannot build ([Lifecycle and visibility](#lifecycle-and-visibility)), a handler result that cannot be serialized or is past the result ceiling, and a waited job's failure, timeout or missing result rethrown (`JobFailedException`, `ChildGroupException` and `JobWaitTimeoutException` from `ThrowIfFailed`, `ThrowIfAnyFailed` and `ValueOrThrow`, and `JobResultMissingException` from `ValueOrThrow` on a success that stored no result) are non-retryable: the job lands terminal `Failed` immediately (reason `non-retryable-exception`) without consuming retry budget, since retrying cannot change the outcome.
A permanent job instead settles that firing as failed and returns to `Idle` for its next one, as a spent budget does.
The rule holds for every wait that throws them, a handler's own `IJobs.WaitAsync(...)` with a timeout included, where the waited job may still finish: `ThrowIfFailed()` after that wait timed out fails the job for good, so read the outcome's `TimedOut`, or catch `JobWaitTimeoutException`, where a later attempt should wait again.

Every exception Acta has no reason to call final is retried, an `ArgumentException` or your own validation error included: only the application knows that a type can never succeed.
Declare the types that are final once, where the app is wired:

```csharp
builder.Services.AddActa(j =>
{
    j.DoNotRetry<ArgumentException>();
    // ...
});
```

A declared type, and every type derived from it, then ends a job exactly as the list above does.
Only the thrown exception is matched, never one it wraps, and Acta's own `sys.` jobs keep the built-in list.
One thrown by an attempt that was already cancelled, by a timeout or a lapsed lease, is left to the retry budget, since a cancellation can surface as any exception.
`ctx.FailAsync` stays the way to end one job from inside its handler for a reason no exception type carries; it stops a permanent job, where a non-retryable exception fails only the firing.

Handlers should not return failure-as-result unless the domain considers that a successful outcome.

`OperationCanceledException` linked to the attempt token maps to cancellation, not generic failure.
An unrelated `OperationCanceledException` is treated as a normal failure.

### JobContext

`JobContext` is the handler-facing orchestration surface, supplied either as a method parameter or by scoped constructor injection.
The framework creates one DI scope per attempt and registers `JobContext` as scoped.
If both constructor-injected and method-parameter `JobContext` appear, they must resolve to the same instance for the attempt.

Minimum guaranteed surface categories:

* Identity and lineage.
* Expiry.
* Steps.
* Signals.
* Durable timers.
* Durable variables.
* Child jobs.
* Transition helpers.
* Alerts.

`ctx.CreatedAtUtc` is when the job was created, by the database's clock, and it is the same at every execution, so a job's age is the time since.
A permanent job is one job that every firing runs, so there it is when that job was first created, not when a firing came due: each entry of `ctx.TriggeringSchedules` carries the instant its schedule came due in `OccurrenceAtUtc`, and the list is empty on a firing triggered by hand.

A child is started from its input, `ctx.CallChildAsync("ship", order)`, which finds the job by the input's type, or from the manifest's generated call, `ctx.CallChildAsync("ship", ShippingJobs.Ship(order))`, which names the job and, for a job with a result, answers `JobOutcome<TResult>` with no type argument.
`EnqueueChildAsync` takes both forms too.
Use the call when two jobs share an input type: it names the job and its namespace.

`WaitChildAsync` and `WaitChildrenAsync` wait on this job's own children.
A job enqueued any other way, `jobs.EnqueueAsync` from the handler among them, is not a child, and a wait on it fails the job at once: only a child tells its parent that it finished.

### Child-job groups: Map and WaitChildren

| Convenience | Shape |
| --- | --- |
| `ctx.WaitChildrenAsync(children)` | Wait for children you enqueued; outcomes in caller order. |
| `ctx.MapAsync(group, items)` | Fan-out keyed by a stable item key; outcomes per item, typed when each child is a generated call, and one `configure` for every child. |

```csharp
// One child per order; each outcome carries that child's typed result.
var labels = await ctx.MapAsync("label", orders, o => o.Id, o => ShippingJobs.PrintLabel(new PrintLabel(o.Id)));
labels.ThrowIfAnyFailed();
var printed = labels.Items.Select(item => item.Outcome.ValueOrThrow()).ToList();
```

The [map and wait how-to](../learn/200-durable-execution/215-map-wait-children/) runs both forms.

Each child is an ordinary job, and a group is ordinary `EnqueueChildAsync` calls plus a wait on each child, not a workflow runtime.
Every child, alone or in a group, ends in a `JobOutcome`.
They wait for every child and return every outcome: they never fail fast or cancel siblings, and throw only when asked (`ThrowIfAnyFailed`).
A failed child stays failed on replay until restarted.
Its newer outcome is recorded on the parent when it lands or is cancelled, even after the parent finished, so a parent restarted afterwards reads it; a wait that had already timed out keeps its timeout.
Each also takes a `TimeSpan timeout`, one deadline for the whole group that cancels only the members still running and reports `TimedOut` in the outcome.

A map's children are keyed deterministically: `{group}/{key}` when the key is lowercase letters, digits and single dashes, and a hash of any other key, so lowercase a key you want to read in the name.
No child name holds a `/`, so a map's children never share a key with another map's or with a child you named yourself; reusing a group name with the same key lands two starts on one child.
A replay starts only the children it has not started: one already started is answered from its row, without its input or `configure` built again or the start's checks run again.
Groups do not limit concurrency; use concurrency keys or worker capacity.
How-to `215-map-wait-children` shows both.

### Polling until something is ready

A system that can call back raises [a signal](#steps-variables-signals-and-timers), and the job waits for it.
One that cannot is asked again: the handler reschedules itself, each time with a longer delay.

```csharp
private static readonly Backoff Poll = Backoff.Parse("5s..5m x2");

[Job("import-export", Deadline = "2d")]
public async Task Handle(ImportExport input, JobContext ctx, CancellationToken ct)
{
    var export = await partner.FindExportAsync(input.ExportId, ct);
    if (export is null)
    {
        await ctx.RescheduleAsync(Poll.DelayFor(ctx.ExecutionNumber), "export not ready");
    }

    await ctx.RunStepAsync("import", step => ImportAsync(export, ct));
}
```

`RescheduleAsync` ends the execution, holds no worker while the job waits, and charges no failure, so `MaxAttempts` never ends a job that only polls.
Bound it with a `Deadline`, which cancels the job when it would next run past it, or with `ctx.FailAsync` past a number of polls.

`Backoff.DelayFor(attempt)` is the delay an automatic retry on the same curve would wait after that attempt: here 5 seconds after the first, then 10, then 20, up to 5 minutes, each moved by the curve's jitter, 10% unless the text says otherwise.
Jitter is drawn at each call, so a handler that also logs the delay calls `DelayFor` once and keeps the answer.

`ctx.ExecutionNumber` is 1, 2, 3 in a job that only polls, and it counts every claim of the job: a retry after a failure, a resume after a wait, the claim after a lost lease, and one that a full concurrency key or a rate limit turned away before the handler ran.
The failures alone are `ctx.FailureCount`, which a job that only polls never moves, so it is the number for retries and not for polls.
So a job's first poll can sit later on the curve than its first point: a job that slept once before it asked is at 2, and waits about 10 seconds.

A schedule's occurrence is a job of its own by default and starts at 1.

Two kinds of job count their polls themselves:

- A job with a concurrency key, a `ConcurrencyLimit` or a `RateLimit`: each claim that the key or the rate turns away moves the number, so behind a busy key the delays grow without a poll between them.
- A permanent job: it never goes back to 1, so after enough firings each poll would wait the longest delay.

One variable holds the firing's id and the count.
On a permanent job the count starts again when `ctx.FiringId` changes, and on any other job that id never changes, so the same lines serve both:

```csharp
public sealed record PollCount(Guid? FiringId, int Count);

var last = await ctx.GetVariableOrDefaultAsync("polls", new PollCount(ctx.FiringId, 0));
var count = last.FiringId == ctx.FiringId ? last.Count + 1 : 1;
await ctx.SetVariableAsync("polls", new PollCount(ctx.FiringId, count));
await ctx.RescheduleAsync(Poll.DelayFor(count), "export not ready");
```

The read and the write are each a database call of their own, which a poll counted by `ctx.ExecutionNumber` does without.
A permanent job's handler also names a step by its firing, `$"import.f{ctx.FiringId:N}"`, because under one name every later firing gets the first one's result: [the step's idempotency key](#the-steps-idempotency-key).
A permanent job declares no `Deadline`, and `ctx.FailAsync` stops it for good, so past a number of polls its handler throws a type declared with `DoNotRetry`: that firing fails, and the next one runs as usual unless the job's `FiringFailurePolicy` is `Pause`, which pauses its schedules.
How-to [306-reschedule](../learn/300-failure-and-recovery/306-reschedule/) runs the first form.

### Waiting for a prerequisite

A job that needs something before it can work, a login, a server that answers, a clock that has been set, asks for it at the top of the handler and reschedules itself while it is missing:

```csharp
if (!await printer.IsOnlineAsync(ct))
{
    await ctx.RescheduleAsync(TimeSpan.FromMinutes(1), "printer offline");
}
```

- A reschedule charges no failure, where a throw would spend an attempt of `MaxAttempts`.
- The check is a bare line, so every execution asks again, a retry and a resume after a wait included.
- A job in a lane holds its lane while it waits this way, and a `Deadline` bounds the wait.
- A prerequisite whose arrival something can announce is [a signal](#steps-variables-signals-and-timers), and the job then asks nobody.

### CancellationToken semantics

An attempt has one cancellation token, not a logical-job token: the handler's `ct`, also `ctx.CancellationToken`.
It can cancel due to external cancellation, timeout, worker shutdown, a lost lease or lock, or a `ctx` write refused because another execution now holds the job.
No call on `ctx` takes a token: each is cancelled with the attempt.
A step body, a lock action and a variable factory take none either and use `ct`.
A body that needs a shorter limit links its own source from `ct`, and a wait that needs one takes its `timeout`.
When a step body or a variable factory returns, Acta records its result even if the attempt was cancelled while it ran, as long as the attempt still holds the job, and a later replay reuses the recorded result.

| Cancellation cause   | Final/retry behavior                 |
| -------------------- | ------------------------------------ |
| external cancel      | `Cancelled`                          |
| execution timeout    | retry or fail per policy             |
| worker shutdown      | retry / reclaim                      |
| lease lost / revoked | retry (`attempt-aborted`), or reclaim (`lease-expired`) once the lease lapses |
| write refused        | nothing for this attempt: the write changed nothing, and the execution that holds the job decides |

The handler honors the token; the framework records the cause and chooses the final transition.
A handler that runs on past its execution timeout cannot be stopped from outside: it keeps its lease and its locks until it returns, and the worker logs an error naming the job once it has run more than half a lease past the timeout ([known limitations](./known-limitations.md#execution-model)).

### Lifecycle and visibility

Instance handlers resolve from a DI scope created for each attempt, so no registration is required; handler methods and their types must not be private, and a handler method cannot be generic.

A handler type registered in DI, such as a typed client from `AddHttpClient<WebhookJobs>()`, is resolved as registered and DI owns its lifetime.
A Singleton registration is one instance shared by every concurrent attempt, so it must be thread-safe.
An unregistered handler type is constructed from the attempt scope and disposed when the attempt ends, through `DisposeAsync` when it has one; a dispose that throws fails the attempt like a handler exception.

A handler DI cannot build, such as one whose constructor takes a service nobody registered, fails its job on the first attempt with `HandlerActivationException` (reason `non-retryable-exception`) and is never retried, since every retry would build it from the same registrations.
Its message names the handler type and the missing service, and the job's failure, `jobs explain`, and the final-failure alert carry it.
Register the service, deploy, and restart the job.

### Diagnostics

The generator reports these at build time.
All are errors unless noted.
A generator error can exclude a job from its manifest.
An analyzer error fails compilation independently of manifest generation.
Each id's help link, which the IDE shows on the diagnostic, opens its section of [diagnostics.md](diagnostics.md) at the commit the package was built from: the cause, the fix, and the smallest example that clears it.

| ID         | Rule                                                                                                                                                                                                              |
| ---------- | --------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `ACTA0101` | Duplicate `[Job]` name within the manifest.                                                                                                                                                                       |
| `ACTA0102` | Invalid `[Job]` name; dotted kebab-case, at most 128 chars, `sys` and the `sys.` prefix reserved for system jobs.                                                                                          |
| `ACTA0103` | Invalid handler signature; the message names the exact violation (parameter order, a second `JobContext` or `CancellationToken`, a `ref`, `out`, `in`, or `ref readonly` parameter, `async void`, nested awaitable, an input parameter after `JobContext` or `CancellationToken`, forbidden `TIn`, a non-collection interface among several input parameters, a generic method or a method in a generic type, a method or type the assembly cannot reach (`private`, `protected`, `private protected`), an instance method of a struct, `JobContext` pairing, an input or result type whose name is not ASCII). |
| `ACTA0104` | Duplicate input type within the manifest (warning); typed enqueue cannot resolve a unique route.                                                                                                                  |
| `ACTA0105` | Invalid `[Job]` policy value (malformed duration, out-of-bounds retry knobs, undefined code, invalid lane, rate, or concurrency value).                                                                                                            |
| `ACTA0106` | A job's generated member name (its call factory, or the argument record of a job taking several parameters) collides with another job's, or with `Descriptors`, the manifest type name, or an `object` member, once separators and case are ignored, such as `send-mail` and `sendmail` (warning); the colliding members are left out and dispatch is unaffected. |
| `ACTA0108` | A schedule faster than once a minute (warning); state `EventRecording`, and `Retention` on a `PerOccurrence` job (the default), to say the rows it writes are intended. |
| `ACTA0121` | Invalid `[Schedule]` declaration (no `[Job]`, invalid or duplicate schedule name, blank expression or environment, a definition that also declares a `Lane`). |
| `ACTA0122` | Invalid schedule expression; cron (Cronos dialect, 5 or 6 fields) or an interval of whole milliseconds, at least one second, and days at most, such as `5m` or `P1D`. |
| `ACTA0123` | `[Schedule]` handler whose input has no accessible parameterless constructor, or that takes several input parameters. |
| `ACTA0124` | Invalid `[Schedule]` policy value: `MaxOutstanding` below 1, an invalid or non-IANA `TimeZoneId`, or an undefined `FullBehavior` or `MisfireStrategy`. |
| `ACTA0125` | `MaxOutstanding` other than 1 on a schedule of an opt-in `Permanent` definition, whose one permanent job holds one occurrence at a time. |
| `ACTA0126` | Incomplete `[Schedule]` expiration: `ExpireAfter` without `ExpireAction` or the reverse, an `ExpireAfter` of zero, or an undefined `ExpireAction`. |
| `ACTA0127` | Incomplete `[Schedule]` source: an expression and `Calendar` together or neither, or a blank or invalid `Calendar` or `Availability` name. Whether the catalog publishes the name is checked at a deploy. |
| `ACTA0129` | Incomplete `[Schedule]` bounds: a `StartAtUtc` or `EndBeforeUtc` that is not a UTC instant written `yyyy-MM-ddTHH:mm:ssZ`, or a start not earlier than the end. |
| `ACTA0131` | Invalid `[JobPayloadFormatDeclaration]` (reserved id, bad or duplicate name/id, not an `IJobPayloadSerializer`).                                                                                                  |
| `ACTA0132` | Invalid `[Job]` payload-format usage (`Format` paired with `InputFormat`/`ResultFormat`, `ResultFormat` on a no-result handler, `none` or `bytes` on a handler taking several input parameters, or a name matching no built-in or declared format). |
| `ACTA0142` | A duration written with an uppercase or calendar unit; durations use lowercase `ms`, `s`, `m`, `h`, or `d`. |
| `ACTA0151` | A `catch` in handler code, or a lambda passed to a third-party delegate wrapper, that can take Acta's control flow (a wait, a sleep, a reschedule or a pause ends the attempt by throwing); catch narrower, rethrow `JobControlException`, or call parking verbs outside external wrappers. |
| `ACTA0152` | A step, variable, signal, timer, child or group name that can never be valid, so the job would fail on it at once. |
| `ACTA0153` | Invalid `[JobNamespace]` name, on the assembly or a class; dotted kebab-case, at most 64 chars, `sys` and the `sys.` prefix reserved for the system namespace. No manifest is generated. |
| `ACTA0154` | A project with a `[Job]` and no `[JobNamespace]`, on the assembly or a class. No manifest is generated. |
| `ACTA0155` | A job whose class, the classes it is nested in, and the assembly declare no namespace, in a project where other classes do. No manifest is generated. |
| `ACTA0156` | Two namespaces of one project whose manifests take one name once case is ignored, such as `a.b` and `a-b` (`ABJobs`). No manifest is generated. |
| `ACTA0157` | A bounded signal or child wait outcome (`SignalWaitOutcome`, `JobOutcome`, `ChildrenWaitOutcome`, `MapOutcome`) is discarded without inspecting timeout/failure (`_ = await ...` silences intentionally). |
| `ACTA0158` | A step, a sleep or a signal wait in a loop, or in a lambda handed to LINQ, `Parallel` or `ForEach`, whose name is the same on every pass (warning): only one pass's body takes effect, only the first pass sleeps, and every pass gets the first wait's answer. Put what tells the passes apart into the name. A call after which the loop always ends is not reported. |
| `ACTA0159` | A type the project declares in its root namespace under the name of a generated manifest, such as a handler class `ShippingJobs` beside `[assembly: JobNamespace("shipping")]`. Rename the type; no manifest is generated. |
| `ACTA0160` | A step of one fixed name that reads its idempotency key, in the handler of a `Permanent` job that calls `ResetStateAsync` (warning): every firing sends the first firing's key. Put the firing or the period into the name. |
| `ACTA0161` | A value that can change between executions (`Guid.NewGuid()`, the clock, a random number, `ctx.ExecutionNumber`, `ctx.FailureCount`, `ctx.WorkerId`) written into a name the handler records or into `IdempotencyKeyFor` (warning): a later execution does not find what an earlier one recorded, or sends another key. Use the input, `ctx.FiringId` in a scheduled job, or a value a step or a variable recorded. |
| `ACTA0162` | A durable wait (`SleepAsync`, `SleepUntilAsync`, `WaitSignalAsync`, `WaitChildAsync`, `CallChildAsync`, `WaitChildrenAsync`, `MapAsync`) handed to `Task.WhenAny`, written in the argument or put into the local task or collection of tasks that is raced (warning): the task the race hands back says nothing about what happened first, and the job parks on that one wait, fails, or succeeds without having waited. Give the wait its timeout, or wait for one signal whose value says which event it was. |
| `ACTA0163` | A job input or result, step result or get-or-set variable uses `object`, `dynamic`, a value tuple, a job handle or `StagedJob`, including in array elements and generic arguments. Store a concrete type, a record or a job ref. |
| `ACTA0164` | A direct `using` or `await using` disposes a connection, transaction or context borrowed from a step. Leave disposal to Acta. |
| `ACTA0165` | An async enqueue options builder can finish after the enqueue. Await its values first. |

Placement on anything but a method (for example a request DTO) is rejected by `[AttributeUsage(AttributeTargets.Method)]` at compile time, not by a diagnostic.

### Serializer validation

At startup, every descriptor input and result format must resolve to a registered serializer.
Missing serializers fail startup before workers claim jobs.

Under Native AOT the JSON serializer has no reflection, so enums take the shape the source-generated context passed to `UseJsonPayloads` declares.
Set `UseStringEnumConverter = true` and camelCase naming on it, the shape a JIT host writes; otherwise a payload a JIT producer enqueued with an enum fails to deserialize on an AOT worker.

### Versioning and compatibility

The job name, `TIn`, `TResult`, and payload formats are durable contract fields; see [contract evolution](#contract-evolution).

### Worked examples

Full examples live in `learn/`.

| Shape                                        | Sample                                                                   |
| -------------------------------------------- | ------------------------------------------------------------------------ |
| `(TIn) → void`                               | [`../learn/000-fundamentals/001-hello-acta/`](../learn/000-fundamentals/001-hello-acta/)             |
| `(TIn, JobContext, ct) → Task<TResult>`      | [`../learn/200-durable-execution/201-durable-checkout/`](../learn/200-durable-execution/201-durable-checkout/) |
| `(TIn, ct) → Task<TResult>`, payload formats | [`../learn/500-payloads/501-payload-formats/`](../learn/500-payloads/501-payload-formats/)   |

## Configuration and options

This section explains the options a host sets.
The source of truth is still `src/Acta/Configuration/JobsOptions.cs` and `src/Acta/Configuration/SqlProviderOptions.cs`; update those XML docs first when behavior changes.
Like the rest of the SDK, the option types live in the single `Acta` namespace: `using Acta;` covers ordinary wiring and direct option use alike.

### Wiring Shape

Every host chooses one durable provider and then declares a worker with `AddWorker(...)`, or nothing more when it only enqueues and reads.

```csharp
builder.Services.AddActa(j =>
{
    j.UsePostgres(pg =>
    {
        pg.ConnectionString = builder.Configuration.GetConnectionString("acta")!;
        pg.Schema = "acta";
        pg.MigrateOnStartup = false;
    });

    j.ConfigureOptions(o => o.DeploymentVersion = builder.Configuration["GIT_SHA"]);

    j.AddWorker<BillingJobs>(w => w.OwnerTeam = "payments");
});
```

`AddWorker<TManifest>(...)` declares definitions and schedules for a deploy to write, and a worker row and a claim loop, for the manifest's namespace, which the project declares once with `[assembly: JobNamespace("billing")]`.
A process that does not run handlers registers nothing to enqueue: a generated call such as `BillingJobs.ChargeOrder(order)` carries its namespace and job name.
It reads as well as it enqueues: a job's status, result, steps and events, the lists, the waits and the control verbs all go through the same `IJobs`, and it can serve the dashboard and the HTTP API.

A class may declare a namespace of its own, which covers its jobs and its nested classes' and gets a manifest of its own, so one project can run several workers:

```csharp
[JobNamespace("cards")]
public static class CardJobs
{
    [Job("charge-card")]
    public static Task Charge(ChargeCard input, CancellationToken ct) => Task.CompletedTask;
}

j.AddWorker<BillingJobs>();
j.AddWorker<CardsJobs>();
```

When the process that enqueues must not reference the worker's assembly, share a contracts assembly.
It holds the input record, the two stored names, and a typed call written by hand.
It has no `[Job]`, so it declares no namespace:

```csharp
// Billing.Contracts
public sealed record ChargeOrder(string OrderId, decimal Amount);

public static class BillingContract
{
    public const string Namespace = "billing";
    public const string ChargeOrderJob = "charge-order";

    public static JobCall<ChargeOrder> Charge(ChargeOrder order) =>
        new(new JobContract(Namespace, ChargeOrderJob, JobPayloadFormat.Json), order);
}
```

The worker project is the one place the namespace line lives, and it takes both names from the contracts assembly:

```csharp
// Billing.Worker
[assembly: JobNamespace(BillingContract.Namespace)]

public static class ChargeOrderHandler
{
    [Job(BillingContract.ChargeOrderJob)]
    public static Task Handle(ChargeOrder order, CancellationToken ct) => Task.CompletedTask;
}
```

The API references the contracts assembly only and registers nothing:

```csharp
await jobs.EnqueueAsync(BillingContract.Charge(new ChargeOrder("order-7", 99.90m)));
```

The call written by hand carries what the worker's generated `BillingJobs.ChargeOrder(order)` carries: the namespace, the job name, and the format the input travels in.
Nothing in the build compares that format with the job's, so a job that sets `InputFormat` needs the same format in the call.
A producer that shares no types enqueues the raw request, `new EnqueueJobRequest("billing", "charge-order", JobPayload.Json(order))`.

`[JobContract]` on the input record writes that call for you.
It names the job's namespace and job name, the generator registers the route as the contracts assembly loads, Native AOT included, and the API enqueues the bare input:

```csharp
// Billing.Contracts
[JobContract(BillingContract.Namespace, BillingContract.ChargeOrderJob, ResultType = typeof(ChargeReceipt))]
public sealed record ChargeOrder(string OrderId, decimal Amount);

public sealed record ChargeReceipt(string ReceiptId);

// The API
await jobs.EnqueueAsync(new ChargeOrder("order-7", 99.90m));
```

`ResultType` declares what the job returns, so a read of the result as another type is refused; `Format` and `ResultFormat` name a format other than the inferred one.
The attribute and its generator come with the `Acta` package, which the call written by hand needs too.
As with that call, nothing in the build compares the attribute with the worker's `[Job]`: both take the two names from the same constants.

#### A copy under another name

`OverrideNamespace<TManifest>(name)` runs a project's jobs under another name in one container, and leaves the `[assembly: JobNamespace]` line as it is.
The worker runs there, and the manifest's generated calls and inputs enqueue there, whichever of the two lines comes first:

```csharp
j.OverrideNamespace<BillingJobs>("billing-eu");
j.AddWorker<BillingJobs>(w => w.OwnerTeam = "payments");
```

The name follows the namespace rule and is as permanent as a declared one.
A container overrides a manifest once: the same name again changes nothing, and another throws.
Every container that enqueues to those jobs states the same override, an EF Core context's `UseActaOutbox(o => o.OverrideNamespace<BillingJobs>("billing-eu"))` included.
One that forgets enqueues under the declared name, `billing`: where nothing deployed that name the enqueue is refused with `EnqueueRejectionReason.RouteUnknown`, and where something did, the job lands there.
An API that holds only the contracts assembly has no manifest to override, so it names the namespace on each call: `jobs.EnqueueAsync(BillingContract.Charge(order), o => o.JobNamespace("billing-eu"))`.

#### Without the generic host

A console tool, a desktop app, or a script that runs no `Microsoft.Extensions.Hosting` host starts Acta with `ActaHost`.
`StartAsync` takes the lines `AddActa` takes, applies the schema where the provider is set to, and starts the registered workers.
`Jobs` is the same `IJobs`, and disposing the host drains the workers and stops them:

```csharp
await using var acta = await ActaHost.OpenSqliteAsync("app.db", j => j.AddWorker<BillingJobs>());

var outcome = await acta.Jobs.CallAsync(new ChargeOrder("order-7", 99.90m));
```

`OpenSqliteAsync` is `StartAsync` with `UseSqliteFile`, which opens the file and migrates it at startup, the setting for an app that owns its file.
Another provider goes through `ActaHost.StartAsync(j => j.UsePostgres(...))`.
`configureServices` on either registers the app's own services, which `Services` resolves; logging is off unless they add it.
`StopAsync` drains without disposing, and throws when a worker's runtime had faulted.

### Provider Options

SQL Server, Postgres, and SQLite all take the one `SqlProviderOptions` type, and all three default to schema `acta`.
SQLite is embedded and has no schemas, so there the schema is the prefix of every Acta name (`acta_jobs`).

| Option | Default | Use |
| --- | --- | --- |
| `ConnectionString` | empty | Provider connection string. Required unless a local helper supplies one. On PostgreSQL and SQL Server a string that sets no connection timeout gets 30 seconds. |
| `Schema` | `acta` | Schema/container for Acta tables, views, indexes, routines, and migration history; on SQLite the prefix of their names. |
| `LedgerName` | none | The name of the ledger this host's database is: a deploy names an unnamed ledger with it, and a ledger that answers to other names refuses the host ([Ledger identity](operator-guide.md#ledger-identity)). |
| `DisplayName` | none | Display text for the ledger, up to 128 characters. A deploy writes a configured value to the `ledgers` row over what it has, and an unset one leaves what is there ([Ledger identity](operator-guide.md#ledger-identity)). |
| `Description` | none | Notes about the ledger, up to 512 characters, written as `DisplayName` is. |
| `Advanced.CommandTimeout` | 30 seconds | Runtime operation timeout applied by the store. |
| `Advanced.DeadlockRetryAttempts` | 5 | How many times a store operation is tried, the first included, when the database aborts it as a deadlock victim or with a serialization failure, or on SQL Server when a state reset finds a signal or a child latch first stored after it began; on PostgreSQL and SQL Server also the schema apply the host runs at startup or for `jobs migrate`. Set `1` to disable retry; `ctx.ResetStateAsync` then throws when it finds such a signal or latch. |
| `MigrateOnStartup` | `false` | Startup creates the database if it is missing and applies. Whether to set it depends on whether the application's login may run DDL and on how the organisation applies migrations: where a deploy step or a DBA does, leave it off and run `<app> jobs migrate` from the deploy step ([Migration ownership](operator-guide.md#migration-ownership)). Either way, startup verifies the migration history and refuses an unprovisioned or mismatched database. |

Local how-tos, demos, and Anvil use `UseLocalDatabase(...)`, which selects a provider from explicit argument, `Acta:Provider`, `ACTA_LOCAL_PROVIDER`, then SQLite as the zero-setup default.

### Peer Ledgers

A host reaches another application's ledger by registering it beside its own and asking `IJobs` for it by name.

```csharp
builder.Services.AddActa(j =>
{
    j.UsePostgres(builder.Configuration.GetConnectionString("acta")!);
    j.AddLedger("analytics", l => l.UsePostgres(analyticsConnectionString));
    j.AddLedger("archive", l => l.UseSqlServer(archiveConnectionString, schema: "jobs"));
});

await jobs.For("analytics").EnqueueAsync(ReportJobs.Rebuild(day));
```

- `For` answers the whole of `IJobs` on the peer: enqueue, read and control, its groups, and the handles it gives out.
  `jobs.As("alice").For("analytics")` records `alice` there.
- The name is the peer ledger's name ([Ledger identity](operator-guide.md#ledger-identity)), so a peer is a named ledger.
  `For` takes a name given to `AddLedger`, and any other, the name of the host's own ledger included, throws `ArgumentException`.
- Nothing connects at startup.
  The first call that connects checks that this build reads the peer's schema and that its ledger answers to the name.
  A peer that fails throws `InvalidOperationException` and is checked again at the next call, so one deployed, named or migrated meanwhile is reached with no restart.
  A call on a transaction of your own is not checked and runs where that transaction is, so pass a peer a transaction on the peer's database.
- A peer belongs to the application that deploys to it.
  The host never migrates it, deploys nothing to it and runs no worker on it: a job enqueued through `For` is one the peer's application deployed, and its workers run it.
  The enqueue wakes none of them, and they find the job at their next poll.
- A ref a peer hands out is addressed to it (`job_...@analytics`), and the host's own ledger refuses it with `LedgerMismatchException`.
  Acta [stores the ref bare](#three-identities), including in a step's receipt, so keep the peer's name beside it and look up the job through that peer.
- A peer takes a connection string and a schema, `acta` when omitted.
  Its command timeout and deadlock retries are the host's.
- The CLI serves the host's own ledger, and a call through a peer records no `acta.*` metric.
  The HTTP API and the dashboard reach another ledger through a `UseApi` line alone, never through a peer's database.
- A line may also say where the ledger's HTTP API is mounted, `j.AddLedger("us", l => l.UseApi("https://us.internal/acta/api"))`, alone or beside a provider.
  The URL is absolute `http` or `https` with no user info, query or fragment.
  `For` takes only a line with a provider.
  A host with a `UseApi` line sets its own `LedgerName`, and no line carries the host's own name: both are checked when the host starts.
  The host's HTTP API sends a request whose `X-Acta-Ledger` header names such a line on to that URL and answers with the ledger's answer; the operator guide's HTTP API section covers the header.
- A host that reaches many ledgers adds its lines in a loop from its own configuration: `foreach (var region in builder.Configuration.GetSection("Regions").GetChildren()) j.AddLedger(region.Key, l => l.UseApi(region.Value!));`.
  The lines are read once, when the host starts.
- `jobs.Ledger.ListAsync(new ListLedgersQuery())` answers the ledgers the host reaches: its own first (`IsHome`), then its lines by name, each with its `ApiUrl`.
  `new ListLedgersQuery(LedgerName: "us")` answers that one ledger or none.
  It reads the host's configuration and the ledger the host loaded, and connects to no other ledger.
  Asked through `For` it answers the same list, the host's.
- A host that selects no provider is a hub: `AddActa(j => j.AddLedger("us", l => l.UseApi("https://us.internal/acta/api")))` with `MapActa` serves the dashboard and the HTTP API over the ledgers its lines name, and holds no database.
  Each of its lines is `UseApi` alone, and it has no `AddWorker`: either one stops the host with a message that names the fix.
  It runs no worker, migration or deploy, and a `jobs` verb prints one line and exits 1.
  `jobs.Provider` and `jobs.Ledger.Current` are null there, `jobs.Ledger.ListAsync` answers the lines, and a call that would read or write a ledger of the host's own throws `LedgerRequiredException`.

### Worker And Cluster Options

`JobsOptions` is validated at startup.
Invalid retention, an executor count out of range, payload caps, alert settings, or lease/heartbeat relationships fail fast.

| Option | Default | Scope | Notes |
| --- | --- | --- | --- |
| `MaxConcurrentExecutors` | `clamp(ProcessorCount * 16, 32, 256)` | per worker | How many handlers a worker runs at once, between `1` and `1024`, from its first job; each `AddWorker(...)` in a process is its own worker with this many. Leave it unset unless a worker must not pass a count ([Worker count and executor count](operator-guide.md#worker-count-and-executor-count)). A claim takes one row for every free executor. |
| `Advanced.SafetyPollInterval` | 1 second | per process | The longest an idle worker sleeps between polls when no wakeup is received; with nothing due sooner, each sleep is between four fifths of it and the whole of it. Must be at least 100 ms; under 1 second every idle worker polls that much more often. |
| `Advanced.HeartbeatInterval` | 45 seconds | coordination invariant | Worker heartbeat cadence, and the only timing value you set, between 250 ms and 6 hours. What a shorter one buys and costs: [Heartbeat and recovery time](./operator-guide.md#heartbeat-and-recovery-time). |
| `Advanced.LeaseTtl` | 180 (derived) | read-only | `HeartbeatInterval` x4. Lease window refreshed while handlers run. |
| `Advanced.WorkerDeadAfter` | 315 s (derived) | read-only | `HeartbeatInterval` x7. No-heartbeat window before crash recovery marks a worker Dead. |
| `Retention` | 90 | cluster data | Acta keeps finished work and its history for 90 days; change it in one place, and a job that should go sooner or stay longer says so (`[Job(Retention = "7d")]`, or `"never"` for 2,147,483,647 seconds, about 68 years). It is the retention of every job that states none, written to its definition at deploy, and how long Acta keeps every event row, audit timeline and execution events alike, every alert row, settled or not, and every terminal worker row, `Stopped` and `Dead` alike. Any whole number of hours from 1 hour to 24,855 days. |
| `Advanced.RunSystemJobs` | `true` | per process | Declares `sys.alerts` and `sys.retention` in the namespace and runs crash recovery. Deploy with the value the workers run with. **Off disables crash recovery**, so a dead worker's jobs stay `Executing`; the runtime warns. |
| `Advanced.MaxInlinePayloadBytes` | 1 MiB | cluster data | The cap on what a caller sends, for inline writes and the HTTP request body. A handler's or a step's result past it is stored with a warning, up to 16 MiB or this cap where it is set higher. |
| `AlertFailureThreshold` | 3 | cluster data | Automatic failure count threshold for escalation. |
| `AlertChannelValidationMode` | `Warn` | startup policy | `Off`, `Warn`, or `Fail` when definitions route to missing alert channels. |
| `ContractDriftMode` | `Warn` | deploy policy | `Warn` or `Fail` when a deploy changes input or result contract columns, removes a durable name, or drops a step's at-most-once guard; `--force` deploys what `Fail` refuses. |
| `DeploymentVersion` | assembly informational version | per process | The version a deploy records and a worker starts as, written to `deployments` and `workers`; it must identify the build and differ across releases. |
| `EnvironmentName` | `DOTNET_ENVIRONMENT`, then `ASPNETCORE_ENVIRONMENT`, then `Production` | per process | Matched against a `[Schedule]`'s `Environments`; a schedule without environments is deployed everywhere. |
| `Advanced.AllowClockSkew` | `false` | startup policy | Downgrades excessive host/database clock skew from failure to warning. |

Set only `Advanced.HeartbeatInterval`, the same on every replica of a namespace: the lease and dead-worker windows derive from it at x4 and x7, and crash recovery runs once a lease.
Long-running handlers stay alive by heartbeating, not by a longer lease.
`AlertReminderInterval` (24 hours) is how often a still-broken job pages again.

Sizing workers and executors against the database is in the operator guide: [Worker count and executor count](operator-guide.md#worker-count-and-executor-count).

### External Outbox Relay

`worker.AddOutboxRelay(name, source => ...)` attaches a producer database's outbox to a namespace; see [the external outbox](#the-external-outbox).

### Handler Policy Lives Elsewhere

Retries, backoff, execution timeout, deadline, retention, alert profile, event recording, priority, concurrency limit, and rate limit are declared on `[Job(...)]`, and schedule policy on `[Schedule(...)]`, not on `JobsOptions`.
An operator overrides the job policy without a deploy through `IJobs.Definitions.UpdateOverridesAsync`, `PUT /definitions/{jobNamespace}/{jobName}/overrides`, or the dashboard: the call replaces the whole override set, a null field clears an override, and the definition's `version` guards a concurrent edit.
Over HTTP the body's `overrides` carries every field, and one it leaves out answers 400; `GET /definitions/{jobNamespace}/{jobName}` answers `overrides` in the same shape, so a client changes fields of it and sends it back whole.
Workers pick the change up on their next heartbeat, within `JobsOptions.Advanced.HeartbeatInterval` (45 seconds by default).
Priority and event recording are copied onto each job when it is enqueued, so an override of either reaches the jobs enqueued after it, and `IJobs.ReprioritizeAsync` moves a queued one.
A permanent job, one job that lives on, takes a new event recording at once, and a new priority at once when it is Idle; one with a firing outstanding takes the priority at the next deploy that finds it Idle.

The default retry policy (`MaxAttempts = 15`, backoff `"1m..1d x2 ~10%"`) keeps a failing job retrying for about 4.4 days before it lands Failed.

#### Concurrency limit

`ConcurrencyLimit = N` (1 to 1024) caps the attempts running at once per concurrency key, cluster-wide.
The key is the enqueue's `ConcurrencyKey`, else the definition name, and a key with no limit admits one at a time.
A slot is held while an attempt runs, not while the job sleeps or waits.
A job that finds every concurrency slot held re-arms Ready after a short bounce without spending a retry; one that loses the race for a free slot tries again, up to the limit, before it re-arms.
Definitions sharing a key share its slots, and its capacity is the largest limit among them.
After a decrease, admissions may use the old limit until every worker's next heartbeat, and a job already holding a slot above the new limit runs on until it finishes or its lease lapses, beside new admissions below it.
To lower the cap at once, let that work drain first.

#### Rate limit

`RateLimit = "N/s"`, `"N/m"`, or `"N/h"` (at most 1000 a second) caps how often attempts start, where the concurrency limit caps how many run at once; a job passes both.
`RateName` names the meter within the namespace (the definition name by default).
Definitions sharing a meter must declare the same rate, and an override on one of them applies to all.

A job that arrives early is booked the next free turn.
A turn under a quarter second away is slept out in process; a farther one re-arms the job Ready at that instant, budget-neutral, with reason `rate-limited`, so a backlog drains at the rate in the order its jobs ask the meter.
A due turn stays due until it starts: a job whose turn has come while the meter allows no start yet keeps its turn, moved to the instant the meter next allows one, and is never booked again behind the queue.
Jobs due at the same moment start in the order they ask, not in the order of their turns.
An override leaves turns already booked at their instants.

The meter caps starts.
With `R` the rate per second and `B` the burst (one second's worth of the rate, at least one), at most `B` attempts start at once and at most `R*T+B` in any `T` seconds, on the database's clock.
A meter of one per second or slower has a burst of one: a strict limit, no two starts closer than its interval.
The bound holds for one setting of the meter; an override takes effect within `B-1` intervals, and turns booked at the old rate still land at their instants.
A job back more than fifteen minutes after its turn, once the sweep has taken it, takes a new turn.
A handler runs a moment after its start is taken, so what a partner API sees can bunch by that moment.

For a partner's quota, read the bound as counts over a window of the rate's own period, a minute for `N/m` and an hour for `N/h`.
A meter of one per second or slower can start one more than it declares: `60/m` up to 61, `100/h` up to 101, `10/h` up to 11.
A faster meter can start one second's worth of its rate more: `600/m` up to 610 in a minute, and `10/s` up to 20 in one second.
A hard cap per second therefore needs half of it declared, `10/s` for a cap of 20.

## Enqueue, schedule, and follow a job

```csharp
var job = await jobs.EnqueueAsync(new ShipOrder(1042));                                           // run now
var later = await jobs.ScheduleAsync(new ShipOrder(1043), TimeSpan.FromMinutes(10));              // run once, later
var invoice = await jobs.EnqueueAsync(BillingJobs.SendInvoice(new SendInvoice(7)));               // JobHandle<Receipt>
var once = await jobs.EnqueueAsync(new SendInvoice(8), o => o.IdempotencyKey("send-invoice:8"));  // JobHandle

JobOutcome shipped = await job.WaitAsync();
Receipt sent = (await invoice.WaitAsync()).ValueOrThrow();
Receipt again = (await once.WaitAsync<Receipt>()).ValueOrThrow();
```

- Each job's member on the generated manifest is a factory (`BillingJobs.SendInvoice(...)`): it takes the handler's input parameters, none when the input carries no data, and returns the job's call.
  A call names its job, so nothing is inferred from the input's type.
  The factory is public, unless the job takes or returns a type other assemblies cannot see: then it is internal, as is the job's argument record.
  Enqueue and schedule take it with options as a `configure` callback, and `CallAsync` takes an optional wait timeout and the same `configure` callback.
- A typed enqueue, of an input or of a job's call, answers a `JobHandle`: the `EnqueueJobResponse` (`JobRef`, `JobId`, `Action`) plus `GetStatusAsync`, `WaitAsync`, `GetResultAsync`, `TryGetResultAsync`, `CancelAsync`, and `ExplainAsync`, each addressed by the job's id, so none spends a query resolving the job.
- Enqueuing a result job's call answers `JobHandle<TResult>`, so the wait and the result read need no type argument; an input-typed enqueue names it: `once.WaitAsync<Receipt>()`.
- `WaitAsync` returns the outcome, never throws it; a timeout (30 seconds by default) or a cancelled token stops the wait, never the job.
  A typed wait on a job that succeeded and stored no result answers a succeeded outcome with no value: `HasValue` and `TryGetValue` are false, and `ValueOrThrow()` throws `JobResultMissingException`.
  A result declared `Task<int?>` is an `int` result, and reads as `int` or as `int?`.
  It throws when no job matches, for a non-positive timeout, when its token is cancelled, and when a typed wait or result read meets a job whose definition, as this process registers it, produces another result type, which an idempotency key shared across definitions can hand back.
  A job of a definition this process does not register is decoded without that check.
- A successful wait's result is the one the execution it saw succeed stored.
- `GetResultAsync<T>` reads a result you expect: it returns the stored result, and throws `InvalidOperationException`, naming the job and its status, when the job has stored none.
  `TryGetResultAsync<T>` reads a result that may not exist yet and answers `(bool Found, T? Value)`, so a stored zero is not mistaken for no result: `await handle.TryGetResultAsync<T>() is (true, var value)`.
  Both are point-in-time reads that never wait; `WaitAsync` follows the job to its result.
- `IJobs.GetInputAsync<T>(jobRef)` reads a job's input, as enqueued or last updated, as its type.
  Like `GetResultAsync<T>` it expects a value: it throws when no job matches, when the job carries no input, and when this process registers the job with another input type.
  `IJobs.TryGetInputAsync<T>(jobRef)` answers `(bool Found, T? Value)` without throwing when the job does not exist or carries no input, and `IJobs.TryGetStepResultAsync<T>(jobRef, stepName)` reads a recorded step's result the same way.
- `IJobs.GetVariableOrDefaultAsync<T>(jobRef, name)` reads a variable the job's handler stored, as its type, from outside the job, for a screen that shows a value the handler keeps for it; `IJobs.TryGetVariableAsync<T>(jobRef, name)` answers `(bool Found, T? Value)` when you need to distinguish an unset variable from a stored default.
  Both refuse a name the handler could not set.
- `IJobs.GetProgressOrDefaultAsync<T>(jobRef)` is how a caller reads a running job: the handler reports how far it has come with `await ctx.SetProgressAsync(percent)`, and `await jobs.GetProgressOrDefaultAsync<int>(jobRef)` answers the last value reported, as its type.
  It reads what the database holds and asks the handler nothing.
  The value stays readable after the job ends, and `ctx.ResetStateAsync()` clears it.
  It answers default when no progress is stored or no job matches; `IJobs.TryGetProgressAsync<T>(jobRef)` answers `(bool Found, T? Value)`, which tells a reported 0 from none.
- `IJobs.GetSignalValueOrDefaultAsync<T>(jobRef, name)` reads the value a signal of the job was raised with, as its type, for a screen that shows the decision a job received; `IJobs.TryGetSignalValueAsync<T>(jobRef, name)` answers `(bool Found, T? Value)`, where `Found` is false for a signal that is not raised and for one raised without a value.
  Both refuse a name a raise would refuse.
- `jobs.Ledger.ListEventsAsync(new ListEventsQuery(Job: jobRef, IncludeChildren: true))` reads the events of a job and of its direct children as one timeline, newest first, for a screen that shows a parent with its children; each event carries the `JobRef` it is about.
  It is one level, not the tree below, and every page reads all their events before it takes the newest, so it suits a parent of tens or hundreds of children, not of thousands.
- `IJobs.ListStepsAsync(new ListJobStepsQuery(jobRef))` lists a job's steps.
  By default a step appears when it succeeds.
  If a record sent on its own fails, a second call in that execution checks for a row and stores a start if it finds none ([step state](./operator-guide.md#step-state)).
  A record that failed on the body's transaction rolls back with it and needs no such check.
  A step a screen shows while it runs stores its start: `await ctx.RunStepAsync("charge-card", () => gateway.ChargeAsync(order), recordStart: true)` lists it `pending` from the moment its body begins, with `CreatedAtUtc` as that moment, and `succeeded` once it is recorded.
  It costs one more database write per step, so mark the steps a screen shows.
  A failed or lost attempt leaves the step `pending` while the job waits for its retry, and the retry runs the body again under the same key.
- `IJobs.GetAsync(jobRef)` states the format and the size of the job's input and of its result (`InputFormatId`, `InputByteLength`, `ResultFormatId`, `ResultByteLength`) and carries neither, and `ListCheckpointsAsync` states the same of each checkpoint's value (`ValueFormatId`, `ValueByteLength`).
  A body is always its own read: `GetInputAsync`, `GetResultAsync`, and `IJobs.GetCheckpointValueAsync(jobRef, CheckpointKind.Signal, "approved")` for one checkpoint's value as stored, null when the checkpoint holds none or does not exist.
- `IJobs.WaitAsync(jobRef)` waits on a job another process enqueued, and `IJobs.GetHandleAsync(jobRef)` rebuilds a handle for it, or answers null when no job matches; `GetHandleAsync<Receipt>(jobRef)` rebuilds the typed handle a call of a result job answers.
- `ScheduleAsync` takes a `TimeSpan`, counted on the database clock and rounded up to whole seconds, or a `DateTimeOffset`, and it accepts the same `configure` callback as `EnqueueAsync`; the time wins over one set there.
  It creates one job; a recurring schedule is `[Schedule]`.
- A job that must exist now and run only when somebody releases it is enqueued far ahead, paused, and released with `RescheduleAsync`:

  ```csharp
  var held = await jobs.EnqueueAsync(new SendInvoice(9), o => o.NextRunAt(DateTimeOffset.UtcNow.AddYears(1)));
  await jobs.PauseAsync(held, "waits for the month's close");

  await jobs.RescheduleAsync(held, reasonMessage: "the month is closed");   // later: runs now
  ```

  The far date keeps a worker from taking the job before the pause lands, and the pause shows an operator that the job is held.
  `ResumeAsync` does not release it, because a resumed job keeps the time it was due at.
- `CallAsync` is enqueue then wait in one call, taking an optional wait timeout and the same `configure` callback as `EnqueueAsync`: `jobs.CallAsync(new SendInvoice(8), TimeSpan.FromMinutes(1), o => o.IdempotencyKey("send-invoice:8"))`.
  A typed result comes through the job's call, `jobs.CallAsync(BillingJobs.SendInvoice(new SendInvoice(7)), TimeSpan.FromMinutes(1), o => o.IdempotencyKey("send-invoice:7"))`, which answers `JobOutcome<Receipt>`; with an input alone it answers `JobOutcome`.
- The raw `EnqueueJobRequest` enqueue answers a `JobHandle` too; the batch, transactional, and child enqueues answer the plain `EnqueueJobResponse`.
- To start work as the app starts, enqueue from an `IHostedService` registered after `AddActa`.
  Hosted services start in the order they were registered, and the one `AddActa` registers checks the database first, creating its tables where `MigrateOnStartup` is set; a `jobs` command exits inside it, so the enqueue never runs under one.
  Every instance and every restart runs that line, so give it an idempotency key: `ActaKey.From("import-catalogue", "startup").PerDay()` for work wanted once a day.

### Same key, different input

An enqueue whose key a job already holds answers that job and drops its own input.
An endpoint that must refuse a key sent again with another input compares the two:

```csharp
var input = new SendInvoice(8);
var job = await jobs.EnqueueAsync(input, o => o.IdempotencyKey("send-invoice:8"));
if (job.Action == EnqueueJobAction.Deduplicated && await jobs.GetInputAsync<SendInvoice>(job) != input)
{
    return Results.Conflict("This key was used for another invoice.");
}
```

`GetInputAsync` reads the job's input as it is now, so after an input update the first request, sent again, reads as a different one.
Two records compare by the values of their properties, and a list in one compares by reference: compare what such a list holds.
The comparison takes the key to be one that only this job's definition uses: a key that a job of another definition holds answers that job, and `GetInputAsync<SendInvoice>` throws where this host knows that job's input to be of another type.

### Enqueue a batch

```csharp
var requests = orders
    .Select(order => jobs.CreateRequest(new ShipOrder(order.Id), o => o.IdempotencyKey($"ship-order:{order.Id}")))
    .ToList();
var enqueued = (await jobs.EnqueueJobsAsync(requests)).Jobs;   // one EnqueueJobResponse per request, in the same order
```

- `CreateRequest` takes what a typed enqueue takes, an input or a job's generated call and the same `configure` callback, and answers the `EnqueueJobRequest` that enqueue would write.
  It serializes the input with the registered serializer and makes no database call.
  It throws, as the typed enqueue does, when no job takes the input type or several do.
- One batch can hold requests for different jobs, and `EnqueueJobsAsync` writes all of them in one round trip, or none when it refuses one.
  A call takes at most 1,000 requests, and several requests at most 64 MiB of payload between them.
  Two of its requests with one idempotency key throw `DuplicateIdempotencyKeyInBatchException` before anything is written, when both are children of one parent, or both have no parent and name one namespace.
  A key that a stored job already holds answers that job with `Action` `Deduplicated`, beside the others' `Inserted`.
  Held by a job of another tenant, it refuses the whole call with `EnqueueRejectedException` and the reason `TenantMismatch`.
- Making a request does not accept it: the enqueue checks the namespace, the definition, the tenant and the parent, and a `Delayed` time counts from the enqueue.
- A request names no transaction and no ledger, so the call that sends it does: `jobs.EnqueueJobsAsync(transaction, requests, ct)` in [your own transaction](#direct-transactional-enqueue), `jobs.For("analytics").EnqueueJobsAsync(requests)` on a [peer ledger](#peer-ledgers).
- It carries no result type either, so a wait for the result of a job in a batch names it: `jobs.WaitAsync<Receipt>(jobRef)`.

### Traces

```csharp
builder.Services.AddOpenTelemetry().WithTracing(tracing => tracing.AddSource("Acta"));
```

- With the `Acta` source in the application's tracing, a job enqueued inside a request is part of that request's trace: `enqueue ship-order`, under it one `execute ship-order` for each attempt, and under an attempt one `step charge-card` for each step whose body ran.
  What the handler traces itself, an HTTP call or a query, sits under its attempt or its step.
- The link is the job's correlation key.
  An enqueue that sets none stores its own span's traceparent there, and a child job inherits its parent's key, so a whole job tree is one trace.
  `o.CorrelationKey("order-1042")` keeps your key instead, and each attempt of that job then starts a trace of its own.
- Nothing is made or stored until the source is listened to.
  [Traces](./operator-guide.md#traces) lists the spans and their attributes.

### Health check

```csharp
builder.Services.AddActaHealthChecks();

var app = builder.Build();
app.MapHealthChecks("/health");
```

- `AddActaHealthChecks()` adds Acta's check, named `acta`, to the application's .NET health checks and returns their builder, so the application's own checks chain after it.
  It is Healthy while work moves, Degraded when it does not, and Unhealthy when the database does not answer or a worker of this host stopped heartbeating.
- Keep it off a liveness probe.
  `AddActaHealthChecks(tags: ["ready"])` tags it for a readiness endpoint, and `failureStatus: HealthStatus.Degraded` keeps a web application in rotation while its jobs database is away.
  [Health check](./operator-guide.md#health-check) lists the levels and what each run reads.

## Transactional enqueue and the external outbox

When a business change and an enqueue must commit or roll back together, use the direct transactional enqueue if the business data and the Acta ledger share one database, and the external outbox if they do not.
With EF Core, either one is a job staged on the context, and the context's registration picks which.
Neither makes execution exactly-once: handlers still own the idempotency of their side effects.

### Staged on an EF Core context

The `Acta.EntityFrameworkCore` package (EF Core 10 and later) lets a context stage a job, and the context's ordinary `SaveChangesAsync` writes it in the transaction that writes the entities.
`UseActa()` enqueues it in the ledger, which is the business database; `UseActaOutbox(...)` writes it as an [external outbox](#the-external-outbox) row for a relay to carry.
The application code is the same under both:

```csharp
services.AddDbContext<ShopDb>(o => o.UseNpgsql(cs).UseActa());          // the ledger is this database
services.AddDbContext<ShopDb>(o => o.UseNpgsql(cs).UseActaOutbox());    // or: an outbox

db.Orders.Add(order);
var send = db.Enqueue(order, o => new SendInvoice(o.Id));
await db.SaveChangesAsync(ct);                                          // the order and the job commit together
JobRef? jobRef = send.Ref;                                              // after the save; bare in outbox mode
```

`db.Enqueue(new SendInvoice(7))` stages an input built now, and `db.Enqueue(BillingJobs.SendInvoice(new(7)))` or `db.Enqueue(order, o => BillingJobs.SendInvoice(new(o.Id)))` stages a generated call.
Every form takes the `configure` callback `EnqueueAsync` takes; `UseActa()`, `UseActaOutbox`, `Enqueue`, and `StagedJob` are in the `Acta.EntityFrameworkCore` namespace.
The context's migrations never hold Acta's tables; [Beside EF Core migrations](./operator-guide.md#beside-ef-core-migrations) says where Acta's own run.

- Under `UseActa`, register the context with `AddDbContext`, `AddDbContextPool`, or `AddDbContextFactory` in the container that holds `AddActa`, and add `.UseActa()` to its options: the save enqueues through that container's `IJobs`.
  `db.Enqueue` on a context without either throws at the call and names the registration to add.
- `UseActaOutbox` needs no Acta container and no ledger connection.
  A staged call goes to the namespace its manifest declares, and the `Table` and `Schema` of `UseActaOutbox(outbox => ...)` name the outbox table the relay's source reads, `acta_outbox` in the connection's default schema unless set (on SQLite, `main`).
  Reference the provider package of the business database (`Acta.Postgres`, `Acta.SqlServer`, or `Acta.Sqlite`), which writes the row, and create the table as [the external outbox](#the-external-outbox) describes.
  A context configured with both `UseActa` and `UseActaOutbox` is refused where it is configured.
- Interceptors run in the order they are added.
  Add `.UseActa()` or `.UseActaOutbox(...)` after a save interceptor that may suppress a save, so Acta sees the suppression and keeps the jobs staged, and before a transaction interceptor that may throw after a commit or a save interceptor that may begin a transaction as a save completes: run first, either hides the commit from Acta or takes the jobs into its transaction.
  An interceptor that suppresses a commit cannot share a context with staged jobs, since Acta takes them as committed.
- An outbox row carries its job's input as JSON with Acta's default options, or as bytes.
  `db.Enqueue` refuses at once what the save would refuse: a default call or one built by hand with a blank name, a job that takes a payload format of the application's own, and a `ParentJobId`, since a row starts a root job.
  The entity form builds its call at the save, so it is checked at once against the loaded jobs that take its input type, and again by its own job as the save builds it.
- Save with `SaveChangesAsync`.
  Acta writes asynchronously only, so the synchronous `SaveChanges` refuses a context with staged jobs and writes nothing.
- A job built from a key the database generates takes the entity form, `db.Enqueue(order, o => ...)`.
  EF Core sets the generated key on the entity object only after its commit, so a call built from `order.Id` before or during the save reads 0; the entity form builds the input or call when the save writes the entity, from a snapshot of its scalar and foreign-key property values (`o.Id`, `o.CustomerId`) with loaded navigation references copied onto it.
  Those copied navigation references still point to the live entity objects, whose own database-generated keys are populated by EF Core only after the commit: when a related entity is also newly inserted in the same save, `o.Customer.Id` or `o.Lines[0].Id` reads 0 inside the callback, so read the foreign key on the saved entity (`o.CustomerId`) instead.
- The save writes its jobs last, inside its own transaction: it opens one even for a one-statement save, whatever `AutoTransactionBehavior` says, and opens one of its own when it writes nothing else.
  Inside a transaction you opened on the context, the jobs join it, and they, their `Receipt`, and their `Ref` are provisional until you commit.
  They are written after EF Core has written the save's changes, so after a save fails inside your transaction, roll the transaction back before you retry: what the save wrote before it failed stays in the transaction.
  Roll the whole transaction back, never to a savepoint, once a save in it has written staged jobs: the context's transaction refuses such a rollback with `InvalidOperationException`, and one sent as SQL undoes the jobs' rows unseen.
- `Ref` is null until a save has written the job: the receipt's `JobRef` under `UseActa`, and under `UseActaOutbox` the bare ref staging returns, which names no job until the relay has carried the row.
  `Receipt` is null until a save has written the job, and always under `UseActaOutbox`.
  A failed or cancelled save keeps its staged jobs, as EF Core keeps the entities it could not save, so the next save writes them; disposing the context drops them, and a pooled context starts each rental with none.
- Under `UseActa` a worker is woken once the jobs commit, so the job is picked up at once; inside your own transaction the wake follows your `CommitAsync`, and a synchronous `Commit` leaves the job to the poll.
  A wake that fails is logged as a warning and never fails the committed save: it costs only pickup latency, since the worker's poll finds the job.
  An outbox row wakes no worker: the relay polls.
- Under a retrying execution strategy, each attempt writes the jobs again in its own transaction, and a transaction you open runs inside `strategy.ExecuteAsync`, as EF Core requires.
  Stage outside it, save inside it with `SaveChangesAsync(acceptAllChangesOnSuccess: false)`, and call `ChangeTracker.AcceptAllChanges()` after it, as EF Core documents: a save that accepts nothing keeps its jobs staged until your transaction commits, which sets their `Receipt` and `Ref`, so a retried attempt writes them again and a later save in the same transaction does not.
  A commit that landed and still reported a failure is retried too: EF Core inserts the rows again and the jobs are written again, while a save of jobs alone writes them once.
  Give such a job an `IdempotencyKey`, so the retry answers `Deduplicated`, and such a row a natural unique key, which turns the retry into a `DbUpdateException`.
  The key covers your own transaction too: when its commit lands and still reports a failure, as EF Core's `verifySucceeded` handles, a save that accepted nothing leaves its jobs staged, and the next save writes them again.
- In a handler, give each step a context of its own from `IDbContextFactory<TContext>`.
  [Ask the step for a context](#using-the-database-in-a-step) with `await step.GetDbContextAsync<TContext>()` to commit what it saves with the step's record.
  A context shared across the attempt keeps a failed step's added rows and staged jobs, and the next step's save, a compensating step's included, commits them.
- On SQLite the save holds the database's one write lock until it commits.
  Code that runs inside the save, such as an interceptor or a `SavingChanges` handler, must not call Acta outside the save's transaction: the call waits for the lock the save holds, and fails with `SqliteException` once `Default Timeout` and `DeadlockRetryAttempts` run out.

### Direct transactional enqueue

Every enqueue shape has an overload that takes your open `DbTransaction` first and inserts the job through it:

```csharp
await using var transaction = await connection.BeginTransactionAsync(ct);
// ... your business writes on the same transaction ...
var receipt = await jobs.EnqueueAsync(transaction, request, ct);   // EnqueueJobResponse, not a handle
await transaction.CommitAsync(ct);
```

With EF Core outside a save, pass `transaction.GetDbTransaction()`.

- You own the transaction: Acta never commits, rolls back, disposes, or retries it.
- No wakeup is published, because Acta cannot know when you commit; workers pick the job up by polling.
- The returned `JobId` and `JobRef` are provisional until you commit and dead after a rollback, so the answer is the plain `EnqueueJobResponse`, not a handle; follow the job after the commit with `jobs.WaitAsync(receipt)`, by its `JobRef`.
  Your own rows' generated ids are provisional the same way: on SQLite a rolled-back id is handed out again.
  `ScheduleAsync` has the same transactional twins.
- On SQLite your transaction holds the database's one write lock, so every Acta write in the process (claims, completions, other enqueues) waits for it, as long as the connection string's `Default Timeout` and then through `DeadlockRetryAttempts` attempts, after which the caller sees `SqliteException`: keep the transaction short.
  The connection needs only the same `Data Source` as Acta's.
- After any enqueue exception, roll back the whole business transaction.
- Supply a stable `IdempotencyKey` if you may retry the whole transaction after an ambiguous commit.
- On SQL Server, an enqueue whose new `IdempotencyKey` another transaction stores at the same instant fails with error 51205, as a deadlock victim's 1205 does: retry the whole transaction, and the enqueue answers `Deduplicated`.
- On PostgreSQL, CockroachDB, and YugabyteDB, a laned enqueue inside your own transaction requires `READ COMMITTED` (refused with `EnqueueRejectedException`, `Reason = EnqueueRejectionReason.LaneIsolation`; direct SQL calls see `ACTA:ENQ_LANE_ISOLATION`).
  On CockroachDB, a business connection kept at `SERIALIZABLE` can still enqueue non-laned root jobs through `IJobs.EnqueueAsync(tx, ...)` while Acta's own ledger connections run at `READ COMMITTED`; any serialization failure (`40001`) inside your transaction reaches your caller, because Acta never retries a caller-owned transaction (retry your whole business transaction with a stable `IdempotencyKey`, or stage through the external outbox).
  Direct SQL child enqueues (`p_parent_job_id` / `p_parent_execution_number`) rely on `FOR SHARE` and post-lock re-reads and require `READ COMMITTED`.
- A null, closed, or wrong-provider transaction is rejected before any command runs; pointing it at the database that holds the Acta schema is your job.

### The external outbox

When the business database is not the Acta ledger, stage an Acta-shaped row in the business database inside your own transaction, and let an Acta relay carry it across.
Staging needs no DI and no ledger connection: reference your database's provider package (`Acta.Postgres`, `Acta.SqlServer`, or `Acta.Sqlite`) and call the extension on the concrete provider transaction.

1. Create the outbox table in the business database: add `PostgresMigrations.CreateOutboxScript()` (or `SqlServerMigrations` / `SqliteMigrations`) to your own migrations (every statement is existence-guarded, so replaying it is safe), or call `ApplyOutboxAsync` from your deploy step, which creates the table when missing and repairs missing indexes or SQL Server lock-escalation settings ([Migration ownership](operator-guide.md#migration-ownership)).
   Keep its claim indexes and, on SQL Server, its lock escalation setting, since claims depend on them.
2. Stage inside the business transaction:

```csharp
await using var tx = (NpgsqlTransaction)await connection.BeginTransactionAsync(ct);
// ... your business writes ...
var jobRef = await tx.AddToActaOutboxAsync(new EnqueueJobRequest(
    "orders", "send-receipt", JobPayload.Json(orderId)), ct: ct);
await tx.CommitAsync(ct);
```

With EF Core, register the context with `UseActaOutbox()` and stage with `db.Enqueue`, as [Staged on an EF Core context](#staged-on-an-ef-core-context) shows; the save writes the row.
With another ORM, cast the transaction it unwraps to the provider's own, such as `NpgsqlTransaction`.

- Staging returns the bare `JobRef` of the job the relay enqueues for the row, since the row is in no ledger yet ([Three identities](#three-identities)).
  The ref is minted when you stage, so you can store it beside your own rows in the same transaction; like them, it is provisional until you commit.
  A staged request must be a root job (`ParentJobId` null).
- An `IdempotencyKey` is optional and works as on a direct enqueue: when a job, or an earlier row in the outbox, already holds the key, the row is deduplicated onto that job, and the ref staging returned names no job.
- `DelaySeconds` counts from when the relay ingests the row.
- Follow the job afterwards by its ref, `jobs.GetAsync(jobRef)`; null means not relayed yet, or, for a row with a key, deduplicated onto the job that holds the key.

3. Run the relay on a worker of the target namespace.
   The source provider is independent of the ledger's:

```csharp
j.AddWorker<OrdersJobs>(worker =>
    worker.AddOutboxRelay("orders-outbox", source => source.UseSqlServer(businessDbConnectionString)));
```

- `source.Table` and `source.Schema` name a table other than `acta_outbox`, and `source.QuarantineThreshold` (default 5) sets how many rejections a row takes before quarantine.
- The relay brings `sys.outbox`, crash recovery, and `sys.alerts` to the namespace even when `RunSystemJobs` is false.
  A namespace has at most one source.
- An unreachable source fails that relay tick, alerts, and retries; other jobs are unaffected.

Acta refuses an ambient `TransactionScope` when opening a connection of its own.
Use one of the two paths above, or wrap the call in `TransactionScope(TransactionScopeOption.Suppress)` for a deliberate independent commit.

### Relay behaviour

- `sys.outbox` runs every five seconds, which is the pickup floor; change it through the `sys.outbox/default` schedule.
  A tick drains 1,000-row batches until the source runs dry or 30 seconds pass.
- Due rows are claimed in staging order.
  A row staged with a `lane` waits while an older row of its lane is Pending or Claimed, so rows staged into a lane in sequence, in one transaction or in transactions that each commit before the next stages, reach the ledger in that order; a quarantined row leaves the lane.
  A row staged without a `lane` has no staging order even when its definition declares a lane: that lane applies only when the relay enqueues the row, so a row rejected and retried later lands behind rows staged after it.
  Set `lane` on every staged row whose order matters.
- Producer transactions open at the same time have no order between them.
  The relay sees a row only once its transaction commits, so a row whose transaction commits first can be relayed ahead of an older row of its lane whose transaction is still open.
  To keep one lane's producers in order, serialize them in the business transaction, for example by locking the row the lane stands for before staging.
  SQLite runs one writer at a time, so its producers always stage in sequence.
- An open producer transaction never stops the relay, so a SQL Server business database needs no `READ_COMMITTED_SNAPSHOT`.
  The exception is a producer statement that locks a page or the whole table, such as a `TABLOCK` or `PAGLOCK` bulk load: it holds the relay until it commits.
- A delivered row (inserted or deduplicated) is deleted from the outbox.
- An infrastructure failure fails the tick without spending a row's budget, and the tick retries after fifteen seconds, doubling to a minute.
  A routing rejection (unknown job, suspended tenant) retries its row after about one, two, four, and eight minutes and quarantines it on the fifth rejection; the delay doubles up to eight hours under a higher `QuarantineThreshold`.
  Malformed or oversized rows quarantine at once, and so does a row whose ref already names a different job.
- A pass that quarantines a row succeeds: the row keeps its last error and the source's status counts it.
  While the source holds quarantined rows, `sys.outbox` keeps one critical alert open for the namespace, deduplication key `sys.outbox.quarantine`: later quarantines collapse onto it, the first pass that finds the quarantine empty resolves it, and a pass that finds rows with the alert resolved opens it again, so acknowledge it instead.
  While it is open it is delivered again every `AlertReminderInterval`.
- A worker that dies mid-relay holds the whole source, pending rows included, until recovery reclaims `sys.outbox` itself, on the first pass after its lease lapses; its claimed rows come back with it.
  A redelivered row finds its job by the ref and is settled without a second job only while that job exists, so give definitions the outbox targets a `Retention` well past that.
- A lane's rows are claimed head first, one per lane per claim, so a laned backlog drains one row per lane per round trip.
- Quarantined rows stay in the table until an operator requeues or discards them through `IJobs.Outbox`, `POST /outbox/{jobNamespace}/requeue` or `/discard`, or the dashboard's outbox panel.
  The dashboard lists them on a host that registered the namespace's relay.

## Schedules and calendars

Recurring work has its own page: [Scheduling and calendars](./scheduling.md) covers the schedule cursor, delivery and capacity, trigger now, catch-up and misfire, finite schedules, calendars, backfill, the schedule controls, and the deploy order.
A one-off job later is [`ScheduleAsync`](#enqueue-schedule-and-follow-a-job); a scheduled job's test is [below](#testing-a-scheduled-job).

## Contract evolution

A job enqueued before a deploy can run after it, so a new handler must process the payloads already stored.
The `[Job]` name, `TIn`, `TResult`, and the payload formats are durable contract fields.

- **Keep the job name** for changes old payloads survive: an optional, nullable, or defaulted field, a result field old readers tolerate, or new behavior that keeps the meaning of existing fields.
- **Use a new versioned name** (`send-invoice-v2`) when old payloads would be misread or rejected: a renamed, removed, or retyped field, a changed meaning, another input type or payload format, or required data old rows cannot supply.
  Put the new version right under the old one: from then on there are two handlers to maintain, until the old one's rows have finished.
  Keep the old handler registered until none of its rows can still run, wait, or be restarted.
  Dropping a handler cancels nothing: its rows stay Ready until a build carries it again or an operator retires the definition.

A deploy compares the stored input and result type names and payload formats with the build's, by name: it is not a JSON schema check.
It compares the durable names the handler records too ([What a deploy checks](#what-a-deploy-checks)).
`ContractDriftMode` decides what a change does: `Warn`, the default, deploys it and logs a warning; `Fail` refuses the deploy, writing nothing, until it runs with `--force`.

### Renaming a step, variable, signal or timer

Names passed to durable handler APIs are keys into persisted state.
Once a name can exist in a deployed database, keep it and its meaning stable for every retained job that may run, retry, resume, or restart.
A name also stays the same from one execution to the next for as long as the work it names is not done: build it from the job's input, `ctx.FiringId` in a scheduled job, or a value a step or a variable recorded, never from a new GUID, the clock, a random number, `ctx.ExecutionNumber` or `ctx.WorkerId`.
`ACTA0161` reports such a value at build where it is written into the name itself.

| Handler API | On re-entry |
| --- | --- |
| `RunStepAsync("charge-card", ...)` | A succeeded step returns its stored outcome without running the body. |
| `WaitSignalAsync("approval")` | A raised value is read and stays set, otherwise the job suspends; a bounded wait keeps its original deadline. |
| `SleepAsync("cooldown", ...)` | The same timer is observed, not extended. |
| `SetVariableAsync("quote.id", ...)` | Later executions read the same value. Setting `null` removes the variable. |
| `EnqueueChildAsync("capture-payment", ...)` | The existing child is resolved, not created again. |
| `EnqueueChildAsync("notify", ...)` / `MapAsync("invoice", ...)` | The same children are found again. |

Renaming migrates nothing: a renamed step runs again, a renamed signal or timer is a different one, a renamed variable reads as absent, and a renamed child is new work.
A step's stored result type must stay readable, or replay throws `StepResultContractMismatchException`; a step that recorded no result, because its body returned `null`, replays as `null` and so cannot be read as a non-nullable value type.

- Keep the name and make the new code compatible with old stored values.
- Introduce a new name only for new work, gated (for example on a `ContractVersion` field) so old jobs do not perform it.
- Bridge a renamed variable by reading the new name, then the old, and writing the new; never do this for steps.
- Drain the jobs waiting on a signal or timer before renaming it.
- A name or a key built from a ref: a database with no ledger name prints `ctx.JobRef` bare, so `$"lock-{ctx.JobRef}"` is right as it stands.
  On a named ledger `ctx.JobRef` prints the address (`job_...@eu`), and its `@` is refused in a name, so there build a name, a lock key, an idempotency key or an `IdempotencyKeyFor` discriminator from `ctx.JobRef.Bare` or `ctx.JobRef.Value`.
  A key built from the printed ref changes when the database is named ([Ledger identity](./operator-guide.md#ledger-identity)).

### What a deploy checks

A step's name is a contract, and so is every other durable name.
Acta is contract-aware: the build's source generator reads the names each handler records, and the deploy compares them with the names the stored definition holds, so a rename is said before an old step runs its effect again.

```csharp
// The release before:
await ctx.RunStepAsync("charge-card", step => payments.ChargeAsync(invoice, step.IdempotencyKey, ct));
// This release: a job in flight that already charged under "charge-card" charges again under "charge".
await ctx.RunStepAsync("charge", step => payments.ChargeAsync(invoice, step.IdempotencyKey, ct));
```

- The generator reads each step, signal, timer, variable, and child name passed as a constant or an interpolated string (a hole is written `{}`), in the handler, in the methods of the same project it hands its `JobContext` to, and in those of an object constructed with the context, and each step's guard (`atMostOnce: true`).
  A definition stores them as its `manifest`.
- The deploy reports a name the build adds, a name it removes, and a step whose guard changed.
  A removal is drift, and so is a step that lost its `atMostOnce: true`: a job in flight that started the step under the guard and recorded no outcome can run it again.
  Under `ContractDriftMode.Warn` the deploy goes on and logs a warning, and under `Fail` it is refused until it runs with `--force`.
  A guard is lost when the build calls the step unguarded where every call was guarded before, or guards no call of it any more; a guard written as anything but a constant cannot be read and proves nothing.
  An added name or any other guard change is reported and never refused.
- A name built wholly at run time, such as a step named by a variable, cannot be read, and its kind is unknown.
  When the context reaches code the generator does not follow (a method with no body in the project, a virtual or interface call, one more than eight calls deep) or is stored where it cannot follow it, every kind is unknown.
  For each unknown kind the deploy says it could not establish compatibility for that job: unknown is never compatible and never a proof, so no removal is proven there.
- Names recorded by code that obtains the context without being handed it, through `IJobContextAccessor` or a [pipeline behavior](#pipeline-behaviors), are invisible to the build: the deploy neither reads nor flags them.
  Pass the context to such code, or keep its names stable by hand.
- Acta's own `sys.` jobs are not compared, and a definition the build no longer declares keeps what it stored.

Run `jobs deploy --dry-run` before a release to see the report without writing anything ([Contract drift](./operator-guide.md#contract-drift)).

## Testing custom jobs

Test `[Job]` handlers end-to-end with `Acta.Testing`: a real database, the real runtime, and a deterministic single-step drive.
No polling loops, no sleeps, no background worker racing assertions: a tick is one claim plus one handler run, so these integration tests finish in tens of milliseconds.

Runnable version: [`learn/800-testing/801-testing-jobs`](../learn/800-testing/801-testing-jobs/) (`dotnet test learn/800-testing/801-testing-jobs`).

The package is test-framework-agnostic (xUnit, NUnit, MSTest, TUnit).
Its types live in `Acta.Testing`:

| Type | Role |
|------|------|
| `ActaTestHost.StartAsync(...)` | Stands up the full Acta runtime on a throwaway schema and returns the host; `ActaTestHostOptions` adds services and picks the schema |
| `IActaTestHost` | `Jobs` (the public `IJobs` surface), `Services`, `Schema`, `RunOnceAsync`, `RunScheduleOnceAsync`, `RunRecoveryOnceAsync`, `AdmitOnceAsync`, `ForceDueAsync` (rewinds whichever wait, timer, or `NextRunAtUtc` the job is parked on) plus the granular `Force...DueAsync` helpers, `ForceJobAgeAsync`, `SetVariableAsync`, and `ExpireExecutionLeaseAsync` |
| `ActaRunStatus` | What one drive tick did: `NothingClaimed`, `Succeeded`, `Cancelled`, `Failed`, `Retrying`, `Suspended`, `Paused`, `Rescheduled`, `Bounced` |

### The model

`ActaTestHost.StartAsync` builds the same DI container production uses, applies migrations to a unique throwaway schema (default `acta_test_{12-hex}`), deploys your manifest's catalog (namespace, definitions, schedules), and starts its worker row.
It does not start the background claim loop; nothing executes until you drive it.
Its container is not a generic host's: it adds a null logger and an `IHostApplicationLifetime` whose tokens never fire when you register none, but no other host service, so register any your handlers take in `ConfigureServices`.
A tick that answers `Failed` says why in `ExplainAsync(job)`.

Drive execution one tick at a time:

```csharp
var outcome = await host.RunOnceAsync(enqueued, ct);   // claim + execute exactly this job
var outcome = await host.RunOnceAsync("users", ct);          // claim + execute at most one Ready job in the namespace
```

Enqueue, drive, assert, in that order, deterministically.
Assertions go through the same public surface production uses: the `JobHandle` the enqueue answered (`GetStatusAsync`, `GetResultAsync<T>`, `WaitAsync`) or `host.Jobs` (`GetAsync`, `RaiseSignalAsync`).

### Dependency

The test project references the testing package plus the same provider the application uses.

```xml
<ItemGroup>
  <PackageReference Include="Acta.Testing" />
  <PackageReference Include="Acta.Postgres" />
</ItemGroup>
```

A complete runnable version of this setup is how-to [`801-testing-jobs`](../learn/800-testing/801-testing-jobs/).
The database is whatever the test environment provides (local container, CI service, or shared dev server).
Each host targets its own schema, so one database serves many parallel tests.

### First test

The handler under test is a `send-welcome-email` job in a `Users` app: its input is `SendWelcomeEmail(Guid UserId, string Email, string DisplayName)`, and its handler calls `EmailService.SendWelcomeAsync` with those values.
Its `EmailService` dependency is replaced with a fake through `ActaTestHostOptions.ConfigureServices`.

```csharp
using Acta;
using Acta.Postgres;
using Acta.Testing;
using Microsoft.Extensions.DependencyInjection;
using Users;
using Users.Jobs;
using Xunit;

public sealed class FakeEmailService : EmailService
{
    public List<(Guid UserId, string Email)> Sent { get; } = [];

    public override Task SendWelcomeAsync(Guid userId, string email, string displayName, CancellationToken ct)
    {
        Sent.Add((userId, email));
        return Task.CompletedTask;
    }
}

public sealed class SendWelcomeEmailTests : IAsyncLifetime
{
    private IActaTestHost _host = null!;
    private FakeEmailService _email = null!;

    public async ValueTask InitializeAsync()
    {
        _email = new FakeEmailService();
        _host = await ActaTestHost.StartAsync(
            (j, schema) =>
            {
                j.UsePostgres(opts =>
                {
                    opts.ConnectionString = Environment.GetEnvironmentVariable("ACTA_TEST_PG")!;
                    opts.Schema = schema;                  // the throwaway schema the host allocated
                    opts.MigrateOnStartup = true;          // migrate it
                });
                j.AddWorker<UsersJobs>(w => w.OwnerTeam = "growth");
            },
            new ActaTestHostOptions
            {
                ConfigureServices = s =>
                {
                    s.AddSingleton<EmailService>(_email);
                },
            });
    }

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    [Fact]
    public async Task Welcome_email_job_sends_and_completes()
    {
        var userId = Guid.CreateVersion7();
        var enqueued = await _host.Jobs.EnqueueAsync(new SendWelcomeEmail(userId, "ada@example.com", "Ada"));

        var outcome = await _host.RunOnceAsync(enqueued);

        Assert.Equal(ActaRunStatus.Succeeded, outcome);
        Assert.Equal(JobStatus.Succeeded, (await enqueued.GetStatusAsync())?.Status);
        var sent = Assert.Single(_email.Sent);
        Assert.Equal(userId, sent.UserId);
    }
}
```

- The callback receives the schema name.
  Pass it to the provider's `opts.Schema` and set `MigrateOnStartup = true`; the host owns a fresh schema per test class.
  On SQLite the schema is the prefix of every Acta name in the file, and `host.Schema` reports the schema the runtime actually uses.
- `AddWorker<TManifest>()` makes it a worker host.
  Without it the host is enqueue-only (for testing enqueue-side code such as HTTP handlers); `RunOnceAsync` then throws.
- `enqueued` is a `JobHandle`, so its reads address the job directly, and it converts implicitly to `JobLookup` for every `host.Jobs` verb; a `JobRef`, which converts the same way, and `JobLookup.ByIdempotencyKey(...)` address a job something else enqueued, and `JobLookup.ById(...)` is the debug path.
- `RunOnceAsync(enqueued)`, `ForceJobAgeAsync`, `SetVariableAsync`, `ExpireExecutionLeaseAsync`, and every `Force...DueAsync` helper but the schedule's take the job as a `JobLookup`, as `host.Jobs` does, so the handle, a `JobRef`, or `JobLookup.ById(...)` passes.
  The drive routes to the worker that owns the job's namespace, and retries a transiently missed claim for up to five seconds (the claim uses skip-locked reads), stopping as soon as the row can no longer be claimed.

### On SQLite

On SQLite each host takes a database file of its own, and the file is what keeps parallel tests apart:

```csharp
private readonly string _file = $"acta-test-{Guid.NewGuid():N}.db";   // in the test's output folder

public async ValueTask InitializeAsync()
{
    _email = new FakeEmailService();
    _host = await ActaTestHost.StartAsync(
        (j, _) =>
        {
            j.UseSqlite(opts =>
            {
                opts.ConnectionString = $"Data Source={_file}";   // one file per host
                opts.MigrateOnStartup = true;
            });
            j.AddWorker<UsersJobs>(w => w.OwnerTeam = "growth");
        },
        new ActaTestHostOptions { ConfigureServices = s => s.AddSingleton<EmailService>(_email) });
}

public async ValueTask DisposeAsync()
{
    await _host.DisposeAsync();
    SqliteConnection.ClearAllPools();   // release the file before deleting it
    File.Delete(_file);
}
```

With xunit.v3 on the .NET 10 SDK the test project is an executable on Microsoft.Testing.Platform: `dotnet run` in it runs the tests, and `dotnet test` needs the opt-in in `global.json`: `{ "test": { "runner": "Microsoft.Testing.Platform" } }`.
Its analyzer (xUnit1051) asks every call that takes a token for `TestContext.Current.CancellationToken`; the samples here leave the token out to stay short.

### An application with a composition root

An application that registers its services in one method calls the same method in its tests.
The test host calls `AddActa` itself, with the test's provider, and a container has one provider, so `AddActa` stays out of that method.
`Program.cs` calls it beside the method, and a test declares the jobs in the host's callback:

```csharp
// File: ShopServices.cs
using Microsoft.Extensions.DependencyInjection;

namespace Shop;

public static class ShopServices
{
    // What the handlers need, and no AddActa.
    public static IServiceCollection AddShop(this IServiceCollection services) =>
        services.AddSingleton<InvoiceLayout>().AddSingleton<IPrinter, OfficePrinter>();
}
```

```csharp
// File: PrintInvoice.cs
using Acta;

[assembly: JobNamespace("shop")]

namespace Shop;

public sealed record PrintInvoice(string InvoiceId);

public sealed class PrintInvoiceHandler(InvoiceLayout layout, IPrinter printer)
{
    [Job("print-invoice")]
    public Task Handle(PrintInvoice input, CancellationToken ct) => printer.PrintAsync(layout.Render(input.InvoiceId), ct);
}

public sealed class InvoiceLayout
{
    public string Render(string invoiceId) => $"Invoice {invoiceId}";
}

public interface IPrinter
{
    Task PrintAsync(string text, CancellationToken ct);
}

public sealed class OfficePrinter : IPrinter
{
    public Task PrintAsync(string text, CancellationToken ct) => File.AppendAllTextAsync("printer.txt", text + "\n", ct);
}
```

```csharp
// File: Program.cs
using Acta;
using Acta.Postgres;
using Shop;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddShop();
builder.Services.AddActa(j =>
{
    j.UsePostgres(pg => pg.ConnectionString = builder.Configuration.GetConnectionString("shop")!);
    j.AddWorker<ShopJobs>(w => w.OwnerTeam = "orders");
});
builder.Build().Run();
```

```csharp
// File: PrintInvoiceTests.cs, in the test project
using Acta;
using Acta.Postgres;
using Acta.Testing;
using Microsoft.Extensions.DependencyInjection;
using Shop;
using Xunit;

public sealed class FakePrinter : IPrinter
{
    public List<string> Printed { get; } = [];

    public Task PrintAsync(string text, CancellationToken ct)
    {
        Printed.Add(text);
        return Task.CompletedTask;
    }
}

public sealed class PrintInvoiceTests : IAsyncLifetime
{
    private readonly FakePrinter _printer = new();
    private IActaTestHost _host = null!;

    public async ValueTask InitializeAsync() =>
        _host = await ActaTestHost.StartAsync(
            (j, schema) =>
            {
                j.UsePostgres(pg =>
                {
                    pg.ConnectionString = Environment.GetEnvironmentVariable("ACTA_TEST_PG")!;
                    pg.Schema = schema;
                    pg.MigrateOnStartup = true;
                });
                j.AddWorker<ShopJobs>(w => w.OwnerTeam = "orders");   // the jobs, declared as Program.cs declares them
            },
            new ActaTestHostOptions
            {
                ConfigureServices = services =>
                {
                    services.AddShop();                          // the application's own registrations
                    services.AddSingleton<IPrinter>(_printer);   // the later registration is the one a handler gets
                },
            });

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    [Fact]
    public async Task An_invoice_reaches_the_printer()
    {
        var enqueued = await _host.Jobs.EnqueueAsync(new PrintInvoice("inv-7"));

        Assert.Equal(ActaRunStatus.Succeeded, await _host.RunOnceAsync(enqueued));

        Assert.Equal("Invoice inv-7", Assert.Single(_printer.Printed));
    }
}
```

- What else the application's `AddActa` sets for its jobs, such as `UseJsonPayloads` or a behavior, is set in the callback too.
- A registration method that does call `AddActa` with the application's provider fails the host's start: `Acta durable provider 'Postgres' is already registered`.

### Reading the outcome

`ActaRunStatus` tells you what the tick did to the row:

| Outcome | Meaning | Row status afterwards |
|---------|---------|----------------------|
| `Succeeded` | The handler finished normally | `Succeeded`; a permanent job returns to `Idle` until its next firing |
| `Cancelled` | The job settled `Cancelled` (`CancelAsync`, strict deadline, or retired definition) | `Cancelled` |
| `Failed` | The handler threw and the row settled terminally (attempts exhausted, `FailAsync`, or a [non-retryable exception](#exception-semantics)) | `Failed`; a permanent job returns to `Idle` with its firing settled `failed` (unless `FailAsync` or an uncaught `StepInterruptedException` stopped it) |
| `Retrying` | The attempt failed with retry budget remaining | `Ready` (forward-dated `NextRunAtUtc`, `FailureCount` incremented) |
| `Suspended` | The handler parked on a durable sleep, signal wait, or child wait | `Suspended` (signal/child wait) or `Ready` with a pending timer (`SleepAsync`) |
| `Paused` | The handler called `PauseAsync` | `Paused` |
| `Rescheduled` | The handler called `RescheduleAsync` or `RescheduleUntilAsync` | `Ready` (forward-dated `NextRunAtUtc`) |
| `Bounced` | A concurrency/rate gate bounced the claim, or the worker handed back an unrun claim | `Ready` (forward-dated `NextRunAtUtc`, budget untouched) |
| `NothingClaimed` | No claimable row this tick (not enqueued, not yet due, or already claimed) | unchanged |

A first failure of a job with default policy (`MaxAttempts = 15`) returns `Retrying`, not `Failed` or `Suspended`: the row is back at `Ready` with backoff applied, and an accidental exception never masquerades as a normal sleep or wait.

### Testing the retry path

After a failed attempt, `NextRunAtUtc` is pushed forward by the backoff policy (default initial delay `1m`), so an immediate second `RunOnceAsync` spends its five-second retry budget and returns `NothingClaimed` (the row is not due).
`host.ForceDueAsync(enqueued)` (or `ForceJobDueAsync`) makes the row due without touching the policy; to walk the retry path with no forcing at all, give the test job a zero backoff:

```csharp
public static class FlakyJobs
{
    [Job("flaky-step", MaxAttempts = 2, Backoff = "0s")]
    public static Task Handle(FlakyStep input, JobContext ctx)
    {
        // The job's own count of failures decides, so nothing is shared with a test running beside this one.
        if (ctx.FailureCount == 0)
        {
            throw new InvalidOperationException("first attempt fails");
        }
        return Task.CompletedTask;
    }
}
```

```csharp
[Fact]
public async Task Retries_once_then_completes()
{
    var enqueued = await _host.Jobs.EnqueueAsync(new FlakyStep());

    Assert.Equal(ActaRunStatus.Retrying, await _host.RunOnceAsync(enqueued));  // attempt 1 throws
    Assert.Equal(ActaRunStatus.Succeeded, await _host.RunOnceAsync(enqueued)); // attempt 2 succeeds
    Assert.Equal(2L, (await _host.Jobs.GetAsync(enqueued))?.ExecutionNumber);
}
```

With `MaxAttempts = 2`, making both attempts throw turns the second tick into `ActaRunStatus.Failed` and the row terminal.

### Testing a deadline

A job's `Deadline` counts from its creation, so a test makes the job old instead of waiting.
`ForceJobAgeAsync(job, age)` sets the creation that long ago by the database's clock, and the next attempt is judged from there.
Here `process-order` declares `Deadline = "30m"`:

```csharp
var enqueued = await host.Jobs.EnqueueAsync(new ProcessOrder("order-7"));
await host.ForceJobAgeAsync(enqueued, TimeSpan.FromHours(1));

Assert.Equal(ActaRunStatus.Cancelled, await host.RunOnceAsync(enqueued));
```

- With `DeadlineBehavior.Advisory` the handler runs instead, and reads `ctx.IsOverdue` as true.
- Only the creation moves: the job's due instant, its retention and its place in a lane stay, and an attempt that already runs keeps the deadline it started with.
- A permanent job carries no whole-job deadline, so its age ends none of its firings.

### Starting from a stored variable

A handler that continues from a variable, such as the last invoice a synchronization took over, is tested from the value it continues from.
`SetVariableAsync(job, name, value)` stores it, as if an earlier attempt had:

```csharp
var enqueued = await host.Jobs.EnqueueAsync(new SyncInvoices("north"));
await host.SetVariableAsync(enqueued, "last-invoice", 1041L);

Assert.Equal(ActaRunStatus.Succeeded, await host.RunOnceAsync(enqueued));
Assert.Equal(1042L, await host.Jobs.GetVariableOrDefaultAsync<long>(enqueued, "last-invoice"));
```

- The name and the value follow the rules of `ctx.SetVariableAsync`, and null removes the variable.
- The job is any that is not executing: one that has not run yet, one between two attempts, a permanent job between firings, or a finished one before its restart.
  While an attempt runs its variables are the handler's, and the call throws.
- Nothing but the variable changes, and the job's timeline gains no event.

### Testing a scheduled job

The test host runs no background admitter loop, so a `[Schedule]` fires only when the test fires it.
`RunScheduleOnceAsync(lookup)` makes the schedule due, admits it alone, runs the job its firing became once, and answers that job:

```csharp
var job = await host.RunScheduleOnceAsync(new ScheduleLookup("shop", "import-invoices", "hourly"));

Assert.Equal(JobStatus.Succeeded, job.Status);
```

- The handler reads the firing as it does in production: `ctx.TriggeringSchedules` names the schedule and its occurrence, where a firing made by `TriggerAsync` leaves the list empty.
- The job is the occurrence's fresh root under the default `ScheduledDelivery.PerOccurrence`, and the permanent job of a `Permanent` definition, back at `Idle` after a success.
- No other schedule is admitted, due ones included.
- It throws when the schedule admits nothing: a paused one, one with as many unfinished firings as it may have, one of a suspended namespace or tenant, one bound to a calendar, or one with a `StartAtUtc` or an `EndBeforeUtc`, which admits only the occurrences its expression gives.
- It throws as well when the handler did not run, because no worker of the host works the namespace, or a concurrency or rate limit held the firing back.

Two helpers take that path a step at a time, for a test of what a whole pass admits: `ForceScheduleDueAsync(lookup)` moves the schedule's next occurrence and evaluation instant to moments ago, inside the misfire grace, and `AdmitOnceAsync(namespace)` runs one admission pass and reports how many firings it admitted.

Under the default `ScheduledDelivery.PerOccurrence`, admission creates a fresh `JobKind.Occurrence` root job (the schedule itself has no `JobRef`), which `RunOnceAsync` then runs to completion:

```csharp
var lookup = new ScheduleLookup("shipping", "import-files", "hourly");
await host.ForceScheduleDueAsync(lookup);
Assert.Equal(1, (await host.AdmitOnceAsync("shipping")).Admitted);

var occurrence = Assert.Single(
    (await host.Jobs.ListAsync(new ListJobsQuery(JobNamespace: "shipping", JobName: "import-files"))).Items
);
Assert.Equal(ActaRunStatus.Succeeded, await host.RunOnceAsync(occurrence.JobRef));
```

On a definition that declares `ScheduledDelivery = ScheduledDelivery.Permanent`, the schedule owns one permanent job (`schedule.JobRef!.Value`) that sits `Idle` between firings, moves to `Ready` on admission, and returns to `Idle` when `RunOnceAsync` succeeds:

```csharp
var lookup = new ScheduleLookup("shipping", "sync-orders", "every-5s");
var job = (await host.Jobs.Schedules.GetAsync(lookup))!.JobRef!.Value;
await host.ForceScheduleDueAsync(lookup);
Assert.Equal(1, (await host.AdmitOnceAsync("shipping")).Admitted);
Assert.Equal(ActaRunStatus.Succeeded, await host.RunOnceAsync(job));
```

A forced occurrence is admitted under the schedule's own misfire policy, and a paused schedule stays paused.
A schedule bound to a calendar cannot be forced, since the admitter admits only the instants the calendar allows: trigger the schedule immediately with `TriggerAsync`.

A schedule that names `Environments` is deployed only where `JobsOptions.EnvironmentName` is one of them, so a test of it names the environment in the host's callback:

```csharp
j.ConfigureOptions(o => o.EnvironmentName = "staging");
```

Left unset, the name is `DOTNET_ENVIRONMENT`, then `ASPNETCORE_ENVIRONMENT`, then `Production`; where `ConfigureServices` registers an `IHostEnvironment`, it is that one's name.
A schedule the environment leaves out does not exist on the host, and the schedule helpers say so.

### Testing a lost attempt

A worker that dies leaves a lease nobody renews, and recovery hands its job to a new attempt.
A test makes that happen at a line it chooses:

1. The handler waits at a place the test controls: a service the handler takes, which does nothing in the application and waits in the test.
2. The test starts `RunOnceAsync` without awaiting it, and waits until the handler has reached that place.
3. `ExpireExecutionLeaseAsync(job)` ends the attempt's lease, and `RunRecoveryOnceAsync(namespace)` runs one recovery pass, which reports the job in `ReclaimedJobs` and, while the job has attempts left, leaves it `Ready`.
4. The test lets the held handler go.
   What that attempt reports is refused, since recovery took the job from it, and the next attempt runs the handler from the top.

```csharp
pause.HoldNext = true;
var lost = host.RunOnceAsync(job, ct);                             // not awaited: this attempt is the one that is lost
await pause.Reached.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);  // the handler stands at the chosen line

await host.ExpireExecutionLeaseAsync(job, ct);
Assert.Equal(1, (await host.RunRecoveryOnceAsync("billing", ct)).ReclaimedJobs);

pause.Release.TrySetResult();
var outcome = await lost;
if (outcome == ActaRunStatus.NothingClaimed)
{
    outcome = await host.RunOnceAsync(job, ct);
}
Assert.Equal(ActaRunStatus.Succeeded, outcome);
```

The drive that was started first claims the reclaimed job itself once the lost attempt has ended, and answers `Succeeded`, or it claims nothing, and the second `RunOnceAsync` runs the new attempt.
Recovery charges the lost attempt to the job's `MaxAttempts`, so a job lost on its last attempt ends `Failed`, and a permanent job `Idle` with a failed firing.

Assert what the outside world saw.
A step whose body ran in the lost attempt runs its body again when its record is gone: never written, or cleared by a reset.
The body runs under the same idempotency key, so a fake provider that keeps a result under its key shows two requests and one effect.
An at-most-once step whose start is still recorded is the exception: its body does not run again.

Runnable versions: [`learn/800-testing/807-testing-a-crash-after-a-reset`](../learn/800-testing/807-testing-a-crash-after-a-reset/) loses an attempt after `ResetStateAsync` and counts what a payment provider received, and [`learn/800-testing/804-continuous-synchronization-tests`](../learn/800-testing/804-continuous-synchronization-tests/) loses one between two batches of a synchronization.

### Testing orchestration: signals

A handler that waits on a durable signal parks the job; the test releases it and drives the next tick:

```csharp
public sealed record ApproveExpense(long ExpenseId);

public static class ExpenseJobs
{
    [Job("approve-expense")]
    public static async Task Handle(ApproveExpense input, JobContext ctx)
    {
        var approved = await ctx.WaitSignalAsync<bool>("approval");
        if (!approved)
        {
            await ctx.FailAsync("rejected");
        }
    }
}
```

```csharp
[Fact]
public async Task Waits_for_the_approval_signal_then_completes()
{
    var enqueued = await _host.Jobs.EnqueueAsync(new ApproveExpense(42));

    // Tick 1: the handler reaches WaitSignalAsync and parks durably.
    Assert.Equal(ActaRunStatus.Suspended, await _host.RunOnceAsync(enqueued));
    Assert.Equal(JobStatus.Suspended, (await enqueued.GetStatusAsync())?.Status);

    // Release: the signal moves the job back to Ready, due now.
    await _host.Jobs.RaiseSignalAsync(enqueued, "approval", true);

    // Tick 2: the handler resumes past the wait and completes.
    Assert.Equal(ActaRunStatus.Succeeded, await _host.RunOnceAsync(enqueued));
    Assert.Equal(JobStatus.Succeeded, (await enqueued.GetStatusAsync())?.Status);
}
```

The same two-tick pattern covers every re-arming primitive: `ctx.SleepAsync` / `RescheduleAsync` (tick again once due), child jobs (`EnqueueChildAsync`, then drive the child by its ref), and steps (`RunStepAsync` checkpoints replay across retry ticks).

### Asserting results

A handler that returns a value stores it on the job; read it back typed, before anything claims or restarts the job again:

```csharp
var enqueued = await _host.Jobs.EnqueueAsync(new AddNumbers(2, 3));
await _host.RunOnceAsync(enqueued);

var result = await enqueued.GetResultAsync<AddNumbersResult>();
Assert.Equal(5, result.Sum);
```

The audit timeline and tags are on `host.Jobs` too (`host.Jobs.Ledger.ListEventsAsync`, `host.Jobs.Tags`).
For what `IJobs` does not project, such as lease rows, query the schema directly: `host.Schema` names it, and [`data-model.md`](./reference/data-model.md) documents every table.

### Tests that run in parallel

A test runner may run test classes at once, and the tests of one class share whatever its host holds.
A test stays independent when everything it drives and reads is something it created.

- **A host is the unit of isolation.**
  Each `ActaTestHost.StartAsync` gets a schema of its own, so classes that start their own host never see each other's rows.
  On SQLite, give each host its own database file, since the hosts of one file take turns at its one write lock.
- **Tests that share a host share its tables.**
  That is the facts of a class behind one fixture, and every class on a pinned `ActaTestHostOptions.Schema`.
  Give each test its own idempotency, correlation, concurrency and lock keys, built from a value made in the test such as a new `Guid`.
  A project declares its namespace once, so hosts on one schema share it unless each overrides it with a name made in the test, such as `$"users-{Guid.NewGuid():N}"`: `j.OverrideNamespace<UsersJobs>(name)` beside `j.AddWorker<UsersJobs>()` gives the host a namespace of its own, and `RunOnceAsync(name)` then runs only that host's jobs.
  Runnable version: [`learn/800-testing/805-tests-in-one-schema`](../learn/800-testing/805-tests-in-one-schema/).
- **Drive the job you enqueued.**
  `RunOnceAsync(enqueued)` runs that job.
  `RunOnceAsync("users")` runs whichever job of the namespace is due, which on a shared host may be another test's.
- **Take identity from the answer.**
  The `JobHandle` the enqueue returned addresses the job for every read and every verb.
  A job something else enqueued is found by `JobLookup.ByIdempotencyKey(...)` with the test's own key.
  A numeric id written into a test is some other row.
- **Assert on your own rows.**
  Read the job through its handle.
  A list or a count over a namespace also holds whatever else the host has run.
- **Keep handler state out of static fields.**
  Two tests run the same handler in one process, so a static counter or gate belongs to both.
  Register a fake in `ConfigureServices`, one per host, or let the job decide from what it carries: its input, or `ctx.FailureCount`.
- **Make things due, never wait for them.**
  `ForceDueAsync` (and the granular `Force...DueAsync` helpers) brings a retry, a timer, a wait timeout or a schedule to now.
  A sleep sized to the backoff passes on a fast machine and fails on a busy one.

### Host lifecycle and cost

- `IAsyncLifetime` on a test class runs per fact. xUnit creates a fresh test-class instance for every test, so the first-test shape above pays one host (and the full baseline migration: tables, routines, and views) per fact: maximal isolation, slowest.
  To pay it once per class, move the host into an `IClassFixture<>` and inherit a small test base; [`learn/800-testing/801-testing-jobs`](../learn/800-testing/801-testing-jobs/) shows that shape (`ActaHostFixture` + `ActaTestBase`).
  Shared fakes then need per-test-scoped state since the class's facts share one instance.
- Disposal does not drop the schema.
  Throwaway schemas accumulate in the test database; recycle the database periodically, or pin `ActaTestHostOptions.Schema` to a fixed name and reset it yourself.
- Fakes go in `ConfigureServices`.
  It runs after `AddActa`, so it can replace anything the runtime registered as well as register your handler classes' dependencies.
- At-least-once still applies.
  The test host runs the production pipeline; a handler that is not idempotent fails in tests the same way it would in production.
