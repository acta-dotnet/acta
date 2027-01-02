# Release notes

## 1.2.0

Tagged 2027-01-02.
Use `ctx.RunStepAsync` for every step.
If you used `ctx.RunDbStepAsync`, [change the call and its body together](#moving-a-step-to-120): the body now awaits the database where it needs it.
Keep the step's name, and a result type that still reads what is stored, so a stored success replays.
Replace `DbStepContext` with `StepContext`, and rebuild every handler and helper that uses either: `StepContext` is now a class.
The class `IdempotencyKey`, obsolete since 1.1.1, is deleted: move to `ActaKey`, and check first [which keys change](#moving-from-idempotencykey-to-actakey).
With EF Core, ask for the context first.
Review enqueues, writes through injected contexts, the wider reach of [ACTA0163](./diagnostics.md#acta0163) and the new build errors [ACTA0164](./diagnostics.md#acta0164) and [ACTA0165](./diagnostics.md#acta0165) before upgrading.
Upgrade all Acta packages together.
The database schema is unchanged, and no migration ships.

### Why 1.2.0 comes three days after 1.1.1

A load test on 1.1.1 showed a defect that every release since 1.0.0 carries.
On PostgreSQL and SQL Server, a step that wrote to the database held a thread while it waited for a pooled connection.
Enough waiting steps could keep the others from giving their connections back, so connection requests timed out and jobs ran again.
A host with seven or more cores could meet it on the default settings.

Waiting a month would have left every published release exposed, with fewer handlers at once as the only advice.
The project judged that waiting would also leave more applications with the edit to make.

The old calls handed the body its connection, transaction or EF Core context directly, so a body that awaits the connection has to change.
The project removed those calls with no release of warning, so that no caller stays on the blocking path, and removed `RunDbStepAsync` in the same release, so that you edit each step once.
SQLite callers make the same edit, although its driver still opens a connection synchronously.

The [freeze policy](./compatibility-and-support.md#freeze-policy) keeps stored data compatible across a rolling upgrade through all of 1.x.
It keeps a change you must make for a minor release, whose notes name it first, and it asks for no earlier warning.

The figures [below](#the-stall-and-what-ends-it) measure the end of the stall, not a faster engine.
Before the tag, one run of the whole release suite passed on the code this release ships, on PostgreSQL, SQL Server and SQLite ([evidence](#evidence)).

### The stall, and what ends it

From 1.0.0 to 1.1.1 `ctx.RunDbStepAsync` took its connection where its body first read `step.Transaction`, `step.Connection` or `step.Db<T>()`, and such a read cannot wait without holding its thread.
With more steps in flight than the pool has connections, the waiting reads held the thread pool's threads, the steps that had a connection could not run on to give it back, the waits timed out, and jobs retried about a minute later.
A worker runs up to 256 handlers at once and both server drivers pool 100 connections unless told otherwise, so a host with seven or more cores could meet it.

PostgreSQL and SQL Server now await a pooled connection without holding a thread.
SQLite still does its database work synchronously.

One worker ran 1,000 four-stage workflows of queued jobs with 256 executors and a pool of 100 connections.

| Work | 1.1.1 | Jobs retried | 1.2.0 |
|---|---:|---:|---:|
| SQL Server, plain commands | 104 s | 154 | 0.88 s |
| PostgreSQL, plain commands | 134 s | 212 | 0.42 s |
| PostgreSQL, EF Core | 151 s | 303 | 0.68 s |

Each 1.2.0 figure is the median of three runs on this release's code, and no run retried a job.
At 32 executors against 100 connections, both versions took about the same time and neither stalled.
The release suite writes through a step only in its crash scenarios and never makes enough such steps compete for connections, so no release run could meet the stall.
Two checks are new: a source check that rejects the blocking calls it lists, and a conformance test that holds one step's connection back and checks that the step goes on once it is given.
Neither runs a worker against an exhausted pool.
The test measured here does, and it is not published with this release.
Until you upgrade, lower `MaxConcurrentExecutors` so that the workers sharing a pool run fewer handlers than it has connections, with connections left for the application's other work.

### Moving a step to 1.2.0

Make these edits in one pass.

| 1.1.1 | 1.2.0 |
|---|---|
| `ctx.RunDbStepAsync(` | `ctx.RunStepAsync(` |
| `step.Connection` | `await step.GetDbConnectionAsync()` |
| `step.Transaction` | `await step.GetDbTransactionAsync()` |
| `step.Db<T>()` | `await step.GetDbContextAsync<T>()` |

The synchronous getters that caused the stall are gone without a release of warning.
The compiler points out each use.
The same release removes the separate method and its context so callers edit each step once ([freeze policy](./compatibility-and-support.md#freeze-policy)).

Rebuild handlers and helpers that use `StepContext`, even if the body never asks for the database.
The `readonly record struct` of 1.1.1 is now a sealed class.
Pass the instance Acta gives the body.
`default(StepContext)` is now null and equality compares references.
To identify the same step across attempts, compare `step.IdempotencyKey`.

- **Before the first database ask, use `ctx` as usual.**
  A wait can suspend the job unless the step runs at most once.
  A write made on its own stands even when the step later rolls back.
  Give an outside call the step's idempotency key.
  However long it takes, the step holds no connection or transaction yet.
- **From the first ask, do only database work.**
  Ask `step` for a connection, transaction, EF Core context, sequence number or enqueue to begin the transaction.
  Calls on `ctx` that act on the job are refused from that line, even while the connection opens.
  Acta commits the writes on that transaction with the step's success.
- **A requested start commits before the body runs.**
  With `recordStart: true`, a rollback leaves the start in place and the body can run again.
  With `atMostOnce: true`, Acta always stores the start and records a known failure after rollback.
  A start still pending on re-entry interrupts an at-most-once step.
- **Enqueue on the step's transaction with `await step.EnqueueAsync(new SendInvoice(id));`.**
  Pass the input or the generated call and an optional options builder.
  A new job becomes visible at commit, after which Acta tries to wake a worker.
  A deduplicated enqueue can return an existing job.
  `step.EnqueueAsync` also takes a request made with `jobs.CreateRequest(...)`.
  A request with a second options builder no longer builds.
  Write `await step.EnqueueAsync(request with { IdempotencyKey = key });` instead.
  Await the key before configuring an enqueue, since an async options builder can return too soon and now fails the build (`ACTA0165`).
- **The step runs its own writes in turn.**
  `await Task.WhenAll(step.EnqueueAsync(a), step.EnqueueAsync(b))` submits both enqueues and runs them in order.
  A call joins the queue before it builds a request, and the step waits for all admitted calls before it records or releases anything.
  Await your own commands, saves and helper tasks before returning.
  An interceptor or options builder running inside a step call cannot call back into the same step.
  `jobs.EnqueueAsync(transaction, ...)`, `jobs.EnqueueJobsAsync(transaction, ...)` and `jobs.Sequences.NextAsync(transaction, ...)` join the queue only on the step's transaction in the body's async flow.
  A turn checks the attempt and caller tokens before starting work.

### Changes an application makes

**Check where each enqueue runs.**
From the first database ask, `jobs.EnqueueAsync` with no transaction or with another transaction throws `InvalidOperationException`.
In 1.1.1 the job could be stored even when the step rolled back.
This still holds for an independent enqueue before the first ask.
Enqueue with `await step.EnqueueAsync(new SendInvoice(id));`, or enqueue before or after the step, as a child with `ctx.EnqueueChildAsync` or with `jobs.EnqueueAsync` under an idempotency key.
Use `CallAsync`, manual schedule triggers and `AddToActaOutboxAsync` before the first ask or after the step.

**Ask for the first EF Core context before any other database call on the step.**
`GetDbContextAsync<ShopDb>()` now throws after the ledger has opened the transaction for a connection, transaction, sequence number or enqueue.
This prevents using the ledger's credentials or mappings in place of the context's own.
After the first context, other context types and plain commands share its connection and transaction.
Acta compares the data source and database name in the two connection strings.

**From the first ask, write through the step's context.**
`ExecuteUpdateAsync`, `ExecuteDeleteAsync` and `ExecuteSqlAsync` on another context registered with `UseActa()`, the handler's injected one among them, now throw as a save on it already did.
In 1.1.1 such a command committed apart from the step.
Run it on the context of `await step.GetDbContextAsync<ShopDb>()`.
Leave the context on its transaction.
Return a finished value and keep serialization free of side effects.
Reads on another context remain allowed, including SQL that looks like a query but has side effects.

**A direct `using` on a resource borrowed from a step no longer builds** (`ACTA0164`).
Write `var db = await step.GetDbContextAsync<ShopDb>();`.
Omit `using` and `await using` on the connection and transaction too.
Acta disposes these resources after the step ends.
The analyzer follows `WaitAsync`, `ConfigureAwait` and local initializers whose value holds through to the `using`.
It can miss a resource passed through a helper.

**From the first ask, stage jobs only on the step's own `UseActa()` contexts.**
`shop.Enqueue(...)` on the handler's injected context throws there: a save after the step would store the job apart from it, and a replay of the recorded step would skip it.
Enqueue with `step.EnqueueAsync`, or stage on the step's context and call `SaveChangesAsync`.
Synchronous `SaveChanges()` still works without staged jobs.
Staging a job on a `UseActaOutbox()` context and saving a staged job are refused from that ask too.
Another database stores the row, so the job would exist whether or not the step commits.
A call on a peer ledger follows the rule of every enqueue there: `jobs.For("analytics").EnqueueAsync(...)` without the step's transaction throws, and with it commits with the step, which is right only where the peer's ledger is in this job's database.
An enqueue that another database stores goes before or after the step, in a step of its own under that step's idempotency key.

**Store a concrete value or a job ref.**
ACTA0163 checks step results, get-or-set variables and job inputs and results for `object`, `dynamic`, job handles and `StagedJob`, including array elements and generic arguments.
Read the [diagnostic](./diagnostics.md#acta0163) if your serializer supplies a converter.
For a staged job return its `Ref` after saving.

**A tuple as a step's result, a get-or-set variable, or a job's input or result no longer builds** (`ACTA0163`), nor does a type written with one, as `List<(long, string)>` is.
A tuple's items are fields, which by default are not stored: `return (invoice.Id, invoice.Number);` gave the attempt that ran a step's body its numbers, and gave a replay `(0, null)`, with no error, in every release so far.
A job's result that is a tuple gave every reader `(0, null)`, and a job's input gave it to the handler.
Declare a record: `public sealed record Numbered(long Id, string Number);`.

### What an upgrade can notice

- **Let an exception leave the body to roll back.**
  A refused call throws `InvalidOperationException` and follows the usual retry policy if uncaught.
  If the body catches an error and returns, Acta commits what the transaction still holds.
  In 1.1.1 a failed EF Core save that the body caught still failed the attempt; now a body that clears or corrects the tracked changes commits.
  Changes or staged jobs left unsaved still fail the step with `StepFailedException`.
  On PostgreSQL a failed statement aborts the transaction, so the attempt fails unless the body rolled back to a savepoint, as EF Core does for a failed save.
- **A body that never asks the step for the database is an ordinary step.**
  A save through the handler's injected context commits there on its own, apart from the step's record; 1.1.1 refused it inside `RunDbStepAsync`.
  Ask the step for the context so the write commits with the record.
- **Catching a commit error cannot save a surrounding step or get-or-set variable.**
  In 1.1.1 Acta recorded the enclosing result if the body or factory caught `OutcomeUnknownException` and returned.
  A retry then skipped the inner step even if its commit never landed.
  Now the attempt ends and the enclosing result stays unrecorded.
- **An enqueue's answer that a step returned can be read after a replay.**
  `jobs.GetStatusAsync(receipt)` and `ctx.WaitChildAsync(child)` threw `ArgumentOutOfRangeException` on the replay, since the stored answer carries no id; each now reads the job by its ref.
  Acta supplies JSON metadata for single and batch receipts with reflection off.
  Replay keeps the action and the ref's UUID, with `JobId` 0 and `JobRef.Ledger` null.
  Keep a peer's name separately to look up the job there.
- **A commit whose answer is unknown names the step and the provider error.**
  A later attempt, if allowed, replays a stored success.
  If the commit did not land it runs the body again, or interrupts the step under `atMostOnce`.
  A cleanup failure logs a warning and leaves the outcome alone.

### Examples of the edit

With plain commands, ask for the connection and transaction where the body first used either.

```csharp
// 1.1.1
await ctx.RunDbStepAsync("save", async step =>
{
    await step.Connection.ExecuteAsync(sql, args, step.Transaction);
    await jobs.EnqueueAsync(step.Transaction, new SendInvoice(id), ct: ct);
});

// 1.2.0
await ctx.RunStepAsync("save", async step =>
{
    var connection = await step.GetDbConnectionAsync();
    var transaction = await step.GetDbTransactionAsync();
    await connection.ExecuteAsync(sql, args, transaction);
    await jobs.EnqueueAsync(transaction, new SendInvoice(id), ct: ct);
});
```

With EF Core, await the context before any other database call on the step.

```csharp
// 1.1.1
var db = step.Db<ShopDb>();

// 1.2.0
var db = await step.GetDbContextAsync<ShopDb>();
```

Finish calls to other systems before acquiring the connection, so they hold no transaction open.

### Evidence

The engine was certified with one Acta Verify release run on PostgreSQL, SQL Server and SQLite, on `27677f243`, reported in [`docs/reference/benchmark.md`](./reference/benchmark.md) and on [useacta.net/benchmark](https://useacta.net/benchmark).
Four commits follow it: `86a53e7b9` updates three of the dashboard's packages, `2f2d990cd` widens one conformance test, `1273678af` publishes the report, and the tag commit holds these notes and the site's figures.
None changes anything the engine or Acta Verify runs.

- **Result.** PASS in 4 h 56 min: every correctness, fault, and chaos scenario on every database, and every trial's ledger.
  Of the suite's 400 cases, 381 passed, and the other 19 do not apply to their database, each for a written reason.
  The verdict is that one run's, with no scenario run again to reach it.
  It rests on correctness alone; the speeds below are measurements of this machine.
- **An earlier run read inconclusive.** The day before, a release run on an earlier commit of this release read INCONCLUSIVE on one case, SQLite's chaos scenario, and so did the SQLite suite when it ran again on that commit.
  Every job reached an allowed outcome and the ledger was clean, but no kill interrupted an at-most-once charge, which the scenario has to see before it passes.
  Run alone, the scenario passed three times on that commit and three times on 1.1.1: on both, a kill landed about a tenth of a second after a batch of charges came due, so whether it caught one was a race of tens of milliseconds.
  The scenario now gives a SQLite charge two seconds of work, so that one is in flight at every kill (`dd070331a`); no engine code changed for it.
  In the run above, SQLite's kills interrupted 314 charges.
- **Chaos certification.** On the shipped lease timings, 1,000,000 jobs on PostgreSQL and on SQL Server with a worker killed every 5 s: 84 busy kills reclaimed on PostgreSQL and 81 on SQL Server.
  SQLite passed at 10,000 jobs, with 34 busy kills reclaimed.
- **Throughput.** Four PostgreSQL workers polling completed 37,975 fully executed, durably completed jobs per second for 120 s, with p99 921 ms.
  One worker, woken in process, completed 26,437 a second with p99 1.6 s.
  SQL Server completed 18,200 a second on four workers (p99 1.1 s) and 17,797 on one (p99 117 ms); SQLite completed 464 on one worker with p99 40 ms.
  Eight workers over four namespaces completed 38,100 a second on PostgreSQL and 16,302 on SQL Server.
  SQLite's figure, SQL Server's on one worker and both figures over four namespaces are the highest rate held for 120 s, below a rate that held for 60 s and missed at 120; each other figure held for 120 s at the highest rate that had held for 60 s.
- **Drain.** Eight workers over two namespaces drained a backlog of 1,000,000 jobs at 87,964 a second on PostgreSQL and 78,030 on SQL Server (the steady rate on the database clock); one SQLite worker drained 100,000 at 10,453.
  Over four namespaces the eight drained at 135,578 on PostgreSQL and 114,642 on SQL Server.
- **Compared with 1.1.0.** `acta-verify compare` set this run beside 1.1.0's, both on one machine and drive: 239 scenario runs passed both times, and of 108 performance readings 72 showed no clear change, 14 read faster and 22 slower.
  Twenty of the 22 were run again on both builds, back to back, twice a build, and none stayed slower.
  PostgreSQL's drains over two namespaces read, by the whole cohort, 75,435 a second against 93,815 on eight workers, 85,037 against 100,058 on two and 83,358 against 114,106 on four.
  Run again, eight workers read 74,940 and 105,907 against 1.1.0's 89,254 and 95,889, two workers 71,168 and 100,536 against 103,775 and 68,231, and four workers 115,515 and 83,149 against 85,481 and 82,897.
  These are the two bands that 1.1.0's notes record for a PostgreSQL drain on this machine, whichever build runs.
  The drain figure above, 87,964, is a reading in the lower band, and 1.1.0's 121,578 was one in the upper: run again, that steady rate read 87,428 and 123,885 for this release and 98,348 and 121,122 for 1.1.0.
  SQL Server's drain on two workers read 45,348 against 51,601, then 42,764 and 41,004 against 44,109 and 38,353.
  SQLite's rate held for 120 s read 464 against 562, then 536 and 487 against 536 and 402.
  Three p99s read far higher in the run and level when run again: SQL Server's one executor, 106 ms against 43 and then 37 and 38 against 41 and 35; PostgreSQL's mixed payloads, 1.1 s against 338 ms and then 61 and 60 ms against 62 and 61; and its payloads of 64 KB, 1.1 s against 684 ms and then 38 and 31 ms against 29 and 33.
  Twelve more p99s read 2 to 17 ms higher: SQL Server's enqueue of one job per call, three persisted steps, parked work alongside and future high-priority work alongside, and SQLite's payloads of 256 B and of 64 KB, a thousand lanes, operator queries, parked work, future high-priority work, one executor and one hot concurrency key.
  Run again, SQL Server's four read 38 to 63 ms against 36 to 62, and SQLite's eight 20 to 30 ms against 20 to 36.
  Two readings were not run again and stand as read, each a p99 on one step of a ladder: SQL Server's on four workers at 17,300 a second, 665 ms against 427, in a ladder that went on to hold 18,200, and PostgreSQL's over four namespaces at 42,000 a second, 1.2 s against 1.0.
  The faster readings were not run again either: among them SQLite's two drains (9,883 a second against 6,727, and 9,742 against 8,515), SQL Server's drain on one worker (31,357 against 25,578) and on eight over four namespaces (98,348 against 85,653), and SQL Server's ten children and a join on two workers, p99 254 ms against 6.3 s.
  That last row is where 1.1.0's run met a deadlock, and SQL Server counted none in this run.
  Not set side by side: the two crash scenarios around a step, rewritten with the call, and the chaos scenario, changed as above.
- **Gates.** On `dd070331a`, two commits before the run's: the Release build, the formatter, the generated-file check with `--release`, the fast suite (5,693 passed, 3 skipped), Verify's own tests, the three conformance suites (PostgreSQL 2,358 passed and 3 skipped, SQL Server 2,340 and 5, SQLite 2,152 and 139), the EF Core suite, the how-tos' tests, every runnable how-to, the SQL Server suite with read committed snapshot off, the fast suite and the SQL Server suite on the dependency floors, the Native AOT publish, the package smoke test, the pinned names and keys with ICU, with NLS and with invariant globalization, and the dashboard's unit, build, size and browser smoke checks.
  The SQL Server suite also passed on driver 7.1.2, the major that 1.0 hosts carry.
  Of the commits after it, none touches the engine.
  `058d8b3ff` and `2f2d990cd` each change one conformance test, and both are named below.
  `27677f243`, the run's commit, changes the release steps in `CONTRIBUTING.md` and adds the suite file and the two scripts they name.
  `86a53e7b9` came after the run, which the release steps allow only for a test or for documentation: nothing the run builds reads the dashboard's package files, and the dashboard's four checks passed on it.
  On the tag commit's tree the Release build, the formatter, the generated-file check, the fast suite (5,693 passed, 3 skipped), Verify's own tests, the three conformance suites (PostgreSQL 2,363 passed and 3 skipped, SQL Server 2,345 and 5, SQLite 2,154 and 142), the EF Core suite and the package smoke test passed again.
- **A step inside another step.** `2f2d990cd` widens the conformance test that loses an attempt inside an at-most-once step.
  The step now runs alone, inside an ordinary step and inside an at-most-once step, and loses its attempt before its first database ask or with its transaction open.
  In each layout the inner body ran once, nothing it wrote was stored and the job failed, on PostgreSQL, SQL Server, CockroachDB and YugabyteDB.
  SQLite ran the layouts that hold no transaction open, since nothing takes a job there while a body holds the write lock.
- **Upgrade from 1.1.1 and from 1.0.2.** The upgrade proof passed on SQLite, PostgreSQL and SQL Server from each: the packed build applied nothing to a database the published release made, finished the work that release left in flight, and the published release then started again on that database and ran one more job.
  The work left in flight held steps: a finished step's stored result was read back, an ordinary step that lost its attempt ran again under the same key, and a started at-most-once step was not run again.
  On PostgreSQL and SQL Server the two were also at work on one database, each claiming jobs the other enqueued and each finishing the jobs of the other's killed worker.
- **CockroachDB and YugabyteDB.** The PostgreSQL conformance suite ran on one-node CockroachDB and on one-node YugabyteDB, each on a server made for the run, first on `dd070331a` and again on the tag commit's tree.
  On YugabyteDB it passed both times, 2,335 tests with 26 skipped and then 2,340 with 26.
  On CockroachDB the first run failed one test, a new one that loses an at-most-once step before its first database ask: it started its job with a single claim, that claim came back empty while a neighbour held the row, and the test timed out waiting for the step's body.
  The test now claims until the body runs (`058d8b3ff`), and the suite then passed twice, 2,322 tests with 39 skipped, and on the tag commit's tree, 2,327 with 39.
  The three-node run was not repeated, and 1.1.0's stands.
- **Models.** The lease, the wait and the step are modelled in TLA+ under `tests/TlaModels`, and every configuration reported what its expected result says.
  The step's model changed with this release: in each of its three modes it now also runs a body that writes on the step's transaction, with the record and the commit that follow, and five faults written into it each break the property named for them.
  The model runs one step, and leaves out a step inside another.
- **useacta.net.** The homepage states 37,975 fully executed, durably completed jobs per second on four PostgreSQL workers.
  The benchmark report is a page of the site.
- **Not done for this release.** The dashboard's manual accessibility pass (keyboard, a screen reader, zoom).
  The conformance suites on the other PostgreSQL and SQL Server versions, and the suites on the .NET 11 runtime, run in GitHub's checks alone.
  No test in the repository runs a worker against an exhausted connection pool ([the stall](#the-stall-and-what-ends-it)).
- **Release record.** The run's bundle is `20270102T084331710Z-255dffe1360c47628d45fb4920490e70`, and the `result.json` line of its `checksums.sha256` is `ba1b46f1bbefac590e328d9b37538053abca659bbda7ea288365e4f1c6d7e742`.
  Servers: PostgreSQL 18.6, SQL Server 2022 CU27 (16.0.4295.3), SQLite 3.54.0, CockroachDB 26.4.1, YugabyteDB 2026.1.3.1.
  GitHub's checks had not run on this release's commits when these notes were written: they run on the tag, and the packages are published only once every check the publish job waits for is green.

## 1.1.1

Tagged 2026-12-30.
1.1.1 is a patch release: it adds to 1.1.0 and asks nothing of an application.
An application that builds and runs on 1.1.0 builds and runs on 1.1.1 unchanged, on the database it has.
Where warnings are errors, two things need a line each: a call to the class `IdempotencyKey`, and a `switch` of your own that names every `JobLookupKind`.
It adds three things: `ActaKey`, which builds the key that keeps a job from running twice, sequences, which number invoices and orders without a gap, and `ActaName`, which makes a name of a business identifier.
It gives one notice: **the older class `IdempotencyKey` is deleted in 1.2**, and until then it works as it did ([moving to `ActaKey`](#moving-from-idempotencykey-to-actakey)).
Upgrade every Acta package together: a host refuses to start on a provider package of another version than `Acta`.

### What stays as it is

- **The database.**
  No table, routine, view or persisted code changes, and no migration ships.
  A database that 1.0.2 or 1.1.0 provisioned runs 1.1.1 unchanged, and 1.1.0 runs on it again afterwards: the [upgrade proof](#evidence) runs both ways on the three databases.
- **The engine.**
  No statement that claims, completes or recovers a job changes, so the certification and the benchmark of 1.1.0 stand for this release.
- **The public API.**
  It gains members and loses none, and no default changes.
  A class of your own that implements `IJobs`, `ISchedules` or `IActaTestHost` still builds, because each member added there has a default body ([freeze policy](./compatibility-and-support.md#freeze-policy)).
- **What is stored.**
  Job refs, step keys, persisted codes and the keys the class `IdempotencyKey` writes are the ones 1.1.0 wrote.
- **What the two new helpers write, from this release on.**
  Keys and names are stored with jobs, so what `ActaKey` and `ActaName` write is fixed with the release that brings them: a text gives the same key and the same name in every later release, on every runtime and operating system.
  A key is kept exact, a name is converted by steps and a table of letters that the guide prints, and a test holds what each makes of every character.
  One thing is read from the host: a time zone's rules, where a key takes its day from a zone, as a schedule does.

### One notice, for 1.2

**1.2 deletes the class `IdempotencyKey`**, and 1.1.1 says so a minor release ahead: a call to it gives the compiler warning CS0618.
The class works as it did and writes the keys it wrote, and `o.IdempotencyKey(...)` on an enqueue is a method and stays.
`ActaKey` replaces it, since the class shares its name with a type many applications have, takes two segments and no more, and writes a day as a number nobody can read.
It goes early, before applications come to depend on it, and it is the one exception the [freeze policy](./compatibility-and-support.md#freeze-policy) makes to a patch that adds no warning.
Move the call ([how](#moving-from-idempotencykey-to-actakey)), or keep it until 1.2 with `<WarningsNotAsErrors>CS0618</WarningsNotAsErrors>` where warnings are errors.

### What an upgrade can notice

None of these asks for a change in an application, and each can be seen by someone who looks:

- **A caller's wait carries the message a job failed with.**
  `JobOutcome.FailureMessage` was always null outside a handler and now holds the message where one was recorded, and the text of the `JobFailedException` that `ThrowIfFailed()` and `ValueOrThrow()` throw ends with it.
  Code or an alert that matches the whole text of that exception sees another text.
- **`jobs explain` on a Blocked job names the job that holds its lane up**, in place of what Blocked means.
  The headline and the next actions change in `IJobs.ExplainAsync`, over HTTP and in the dashboard alike.
- **Three CLI outputs say more.**
  A line of `jobs schedule list` for a permanent job ends with `job=<ref>`, `jobs schedule get` ends with a `job:` line, and the JSON of both has `jobRef`.
  The help line of `jobs restart` says what a restart does to a permanent job.
- **`jobs debug` on an idle permanent job runs it.**
  It restarted the job, which leaves a permanent job idle, and then failed to claim it.
  It now makes a manual firing and runs that, the output says `firing: manual`, and the event is `job.rescheduled` where it was `job.restarted`.
- **A CLI verb finds its job without `--ns`.**
  A key is looked up in every namespace the application registers, where an application with several was asked for `--ns`, and a target such as `shop/nightly-sync` names the permanent job of that definition, where it answered "job not found".
  A target that names several jobs prints their refs, does nothing and exits 64; that includes a key spelled exactly as the path of a permanent job.
- **A patch may add a member with a default body** to an interface an application implements ([freeze policy](./compatibility-and-support.md#freeze-policy)).
  This one adds `IJobs.Sequences`, `ISchedules.PreviewFromAsync`, and three members of `IActaTestHost`.
  A class of your own that implements one of them still builds and loads, and a call to a member it does not have throws `NotSupportedException` naming the class.
  A decorator of `IJobs` should return the `Sequences` of the instance it wraps.

### `ActaKey`: one job per order, per month, per file

An idempotency key is built as a URI is: segments in order, a colon between them ([the guide](./developer-guide.md#three-identities)).

```csharp
o.IdempotencyKey(ActaKey.From("process-order", order.Id))                          // process-order:1042
o.IdempotencyKey(ActaKey.From("acme", "invoice", 42).PerMonth("Europe/Ljubljana")) // acme:invoice:42:2026-12
o.IdempotencyKey(ActaKey.From("import-file").Hashed(fileBytes))                    // import-file: and the file's SHA-256
```

- **Any number of segments**: texts, whole numbers, Guids, dates, instants and other keys.
- **One job per period**: `PerHour`, `PerDay`, `PerWeek`, `PerMonth` and `PerTimeBucket`, for now or for an instant you pass, and a day, a week or a month by the calendar of an IANA time zone, whose rules are read from the host's time-zone data as a schedule's are.
- **`Hashed`** takes an id over 128 characters, or a file's bytes, and [any tool computes the same hash](./developer-guide.md#computing-a-hash-outside-acta).
  `HashedAsync(stream)` gives the same key for content too large to hold in memory.
- **A missing id is refused**, where a key put together by hand becomes one key for every order.
- **A key is kept exact.**
  Nothing but the white space at a segment's ends is taken off, so `ActaKey.From("customer", -5)` is `customer:-5`, and the same text passed as a plain string is the same key.
- **A key in a job's input or a variable is stored as its text** and read back as the same key.
- **`ActaKey.TryParse(text, out var key)`** checks a key that comes from outside, such as a request's header, without an exception.
  ASP.NET Core calls it for a parameter, so an endpoint takes `[FromHeader(Name = "Idempotency-Key")] ActaKey key` and answers 400 for a text that is no key.
- **The same text serves every key**: a concurrency key and an alert's deduplication key take it as well, as in `o.ConcurrencyKey(ActaKey.From("customer", customer.Id))`.

#### Moving from `IdempotencyKey` to `ActaKey`

**1.2 deletes the class `IdempotencyKey`.**
In 1.1.1 it gives the same keys as in 1.1.0, and a warning.
`o.IdempotencyKey(...)` on an enqueue is a method and stays.

| `IdempotencyKey` | `ActaKey` | The key |
| --- | --- | --- |
| `ForDefinition("invoice", id)` | `From("invoice", id)` | the same |
| `ForTenant("acme", id)` | `From("acme", id)` | the same |
| `ForDefinition("invoice", ForTenant("acme", id))` | `From("invoice", "acme", id)` | the same |
| `PerDay("invoice", id, day)` | `From("invoice", id).PerDay(day)` | `invoice:42:2026-12-29`, was `invoice:42:bucket:1d:20816` |
| `PerHour("invoice", id, at)` | `From("invoice", id).PerHour(at)` | `invoice:42:2026-12-31T23Z`, was `invoice:42:bucket:1h:499655` |
| `PerTimeBucket("invoice", id, at, size)` | `From("invoice", id).PerTimeBucket(size, at)` | `invoice:42:PT15M:2026-12-31T23:30:00Z`, was `invoice:42:bucket:15m:1998622` |

- **A period that already has a job under the old key gets a second one under the new key.**
  Where that would do harm, switch by the period and not by the deploy: every producer of the key takes the new call from one period on, and an earlier period keeps the old call, its retries and backfills included.
- **A `PerTimeBucket` key is about ten characters longer**, and more where its size is under a second, so a key close to 128 characters can be refused.
  A day's and an hour's key are shorter than they were.
- **A name keeps its capitals.**
  The old class turned a definition's or a tenant's name into lowercase, so write it in lowercase to keep the key: `From("acme", id)` for `ForTenant("Acme", id)`.

### Additions

- **Sequences: named counters for numbers an application gives out** ([sequence numbers](./developer-guide.md#sequence-numbers)).
  `step.NextSequenceAsync("invoice")` in a database step, `jobs.Sequences.NextAsync(transaction, "invoice")` on a transaction of your own and `db.NextSequenceAsync("invoice")` on an EF Core context store the number with the row that carries it or give it back, so the series has no gap and no duplicate.
  `jobs.Sequences.NextAsync("invoice")` with no transaction is unique and rising.
  A series you already have goes on from its last number: `jobs.Sequences.EnsureAsync("invoice", atLeast: 104283)` makes the next take answer 104284, and never lowers a sequence.
  `jobs.Sequences.GetCurrentAsync("invoice")` reads where a sequence stands and `jobs.Sequences.ListAsync()` lists them all; a number read is no number to give out, since another take can come first.
  The counters are rows of the `sequences` table that 1.0.0 installed.
- **`ActaName` makes a name from a business identifier** ([names from your own identifiers](./developer-guide.md#names-from-your-own-identifiers)).
  `ActaName.From("printer", "Hall 2/A")` gives `printer.hall-2-a` and `ActaName.From("shop", 7, "Printer/A")` gives `shop.7.printer-a`, for a lane, a tenant, a tag, a schedule or a sequence.
  A letter of the Latin script gives its ASCII spelling, so `Črpalka 3` gives `crpalka-3` and `Straße 12` gives `strasse-12`.
  `From` never throws: what a name cannot hold is discarded, and a text with nothing left gives `default`.
  Two identifiers can give one name, as `Printer/A` and `Printer A` do; `ActaName.Hashed(code)`, a separate call, gives each its own 64 hex digits and refuses a missing one.
  The conversion reads no table of the runtime's, so a text gives one name on every runtime, operating system and globalization setting, and [another language makes it](./developer-guide.md#converting-a-name-outside-acta) from a few steps and one table of letters.
- **`GetJobResponse.FailureMessage`** answers what a Failed job failed with, over HTTP as `failureMessage`.
- **An alert carries its deduplication key** in the list, in the single read and over HTTP, and `new ListAlertsQuery("billing") { DeduplicationKey = "stock-low-bin-7" }` lists one key's alerts in that namespace.
- **`ctx.FailureCount`** is the number of failures charged before this execution: the number to branch on for a retry, where `ctx.ExecutionNumber` also counts resumes and polls.
- **`jobs.Schedules.PreviewFromAsync(schedule, fromUtc, count)`** previews a schedule from an instant of your choice, over HTTP with `fromUtc` on the preview route.
- **`JobLookup.Permanent("shop", "nightly-sync")`** addresses the permanent job of a definition by its name, in every call that takes a job: `jobs.RescheduleAsync` with it runs the job now.
  `JobLookupKind` gains `Permanent`, so a `switch` of your own that names every kind gets a compiler warning until it names this one.
- **`SignalRejectionReasons`** holds the texts a rejected raise answers in `Reason`.
- **CLI** ([built-in control CLI](./operator-guide.md#built-in-control-cli)):
  `jobs schedule trigger <ns>/<job>/<name>` runs a schedule once now, `jobs schedule preview <ns>/<job>/<name>` prints its coming firings in its own time zone and in UTC, `jobs input <job>` prints a job's stored input, and `jobs enqueue <ns>/<job> --input '<json>' --key <key>` enqueues a job once the job's own serializer has read the input, or unchecked, and says so, where this process cannot read it.
- **`Acta.Testing`** ([testing custom jobs](./developer-guide.md#testing-custom-jobs)):
  `host.SetVariableAsync` stores a variable a handler continues from, `host.ForceJobAgeAsync` makes a job old enough for its deadline, and `host.RunScheduleOnceAsync` fires one schedule and runs its job.
  The guide shows a test host beside an application's own registration method.

### Fixes

- **`MigrateOnStartup` accepts an existing database under any name.**
  A name with capitals was refused on PostgreSQL and SQL Server, although only a database that Acta creates needs a name that is safe to write into `CREATE DATABASE`.
- **The guides and `llms.txt`** say how an image without a shell applies the schema, what to do about a class of your own named `IdempotencyKey`, how to hold a job until a person releases it, that a title and a message of an alert are cut to 512 characters, how `Acta.EntityFrameworkCore` puts an enqueue and a step on the context's transaction, and what else than a poll moves `ctx.ExecutionNumber`.
- **In the dashboard a badge stands on the line of the text before it**, as `Declared` after a schedule's name does, and the note beside a section's title on the line of the title.
- **The dashboard's packages** are updated, Svelte 5.63 and Vite 8.4 among them.

### Evidence

1.1.1 has no Acta Verify release run of its own, and 1.1.0's stands for it.
The release ships no migration and changes no table, routine or view, and the statements it adds or changes work on a sequence or read an alert or a job, so the SQL that claims, completes and recovers a job is the SQL that run certified and measured.
What did change is held by the checks below.
Each ran on `f12e93d3b` with these notes in the tree, less this section: the commit after it holds the notes, the home page's release details and the header of `llms.txt`, and changes no code.
Not measured on 1.1.1's binaries, then: the chaos certification and every throughput figure, which stay 1.1.0's.

- **Gates.** The Release build, the formatter, the generated-file check with `--release`, the fast suite (5,638 passed, 3 skipped), Verify's own tests, the three conformance suites (PostgreSQL 2,325 passed and 3 skipped, SQL Server 2,307 and 5, SQLite 2,119 and 139), the EF Core suite, the how-tos' tests, every runnable how-to, the SQL Server suite with read committed snapshot off, the fast suite and the SQL Server suite on the dependency floors, the Native AOT publish, the package smoke test, and the dashboard's unit, build, size and browser smoke checks.
  The SQL Server suite also passed on driver 7.1.2, the major that 1.0 hosts carry.
  The formatter, the generated-file check, the fast suite and the package smoke test, since each package carries `llms.txt`, passed again on the tag commit's tree.
- **Names and keys.** A test holds, as one hash each, what `ActaName` makes of every UTF-16 code unit and what `ActaKey` takes or refuses of each.
  Both gave their hash on .NET 10 and on .NET 11, with ICU, with NLS and with invariant globalization.
  Two more implementations of the name conversion gave the same hash from the guide's steps and table: one in JavaScript, which also gave the same names for 400,000 made-up texts, and one in Python, which an assistant wrote from that section of the guide and nothing else.
- **Upgrade from 1.1.0.** The upgrade proof passed on SQLite, PostgreSQL and SQL Server: the packed build applied nothing to a database the published 1.1.0 made, finished the work 1.1.0 left in flight, and 1.1.0 then started again on that database and ran one more job.
  On PostgreSQL and SQL Server the two were also at work on one database, each claiming jobs the other enqueued and each finishing the jobs of the other's killed worker.
- **CockroachDB and YugabyteDB.** The PostgreSQL conformance suite passed on one-node CockroachDB, 2,289 tests with 39 skipped, and on one-node YugabyteDB, 2,302 with 26 skipped, each on a server made for the run.
  The three-node run was not repeated, and 1.1.0's stands.
- **Models.** The lease, the wait and the step are modelled in TLA+ under `tests/TlaModels`, and every configuration reported what its expected result says.
  No model changed in this release.
  Two files their action maps name did, for `ctx.FailureCount` and for a sequence number taken in a step's transaction, and the models ran after both changes, on an earlier candidate of this release.
  After that run nothing in the folder changed but a sentence of its README.
- **Not done for this release.** The dashboard's manual accessibility pass (keyboard, a screen reader, zoom).
  The conformance suites on the other PostgreSQL and SQL Server versions, and the suites on the .NET 11 runtime, run in GitHub's checks alone.
- **Release record.** Servers: PostgreSQL 18.6, SQL Server 2022 CU27 (16.0.4295.3), SQLite 3.54.0, CockroachDB 26.4.1, YugabyteDB 2026.1.3.1.
  GitHub's checks had not run on this release's commits when these notes were written: they run on the tag, and the packages are published only once every check the publish job waits for is green.

## 1.1.0

Tagged 2026-12-27.
1.1.0 polishes the API before applications depend on it, and carries every fix made since 1.0.2.
It adds a typed request for a batch enqueue, a typed read of a job's progress and `Backoff.DelayFor`.
It removes one enqueue option, `IdempotencyKeyFor`, which stored a key the call did not show, and a step or a get-or-set variable declared as `object`, or one that stores a job handle, no longer builds.
A worker runs a fixed number of executors again, from its first job: `MinConcurrentExecutors` is removed with the rule that added executors under load.
An at-most-once step now stays started when its unknown outcome arrives inside another exception, a step whose result type has no JSON metadata is refused before its body runs, and a restart from the dashboard or the CLI names the failed steps it will run again.
The database stays as it is: the release changes no table, routine, view or persisted code and ships no migration, so a database that 1.0.2 provisioned runs 1.1.0 unchanged.

It is a minor release because some of its changes ask something of an application, and the next section names each.
From this release on, a patch release asks nothing of an application that builds and runs on the release before it, and a change an application must act on waits for a minor release such as this one ([freeze policy](./compatibility-and-support.md#freeze-policy)).
1.0.1 and 1.0.2 came before that rule and did ask for changes, all listed in their sections below.
Three of those changes corrected something 1.0.0 would otherwise have carried through all of 1.x: how a step's idempotency key is made and what a schedule does when it names no misfire strategy, in 1.0.1, and the name of a job's retention, in 1.0.2.
Such a correction costs every deployment that holds work stored, or code written, under the old rule, so its price only rises.
Both releases were out within three days of 1.0.0, when the project knew of no deployment that held stored work, so the changes would never cost less.
The step key could not wait at all: the service a step calls keeps an effect under the key it was sent, so the derivation had to be right before it was frozen, and 1.0.1 froze it.
This release follows the same reasoning: a call that reads wrong is cheapest to change before code is written against it, and Acta is in its first weeks.

### What a consumer must change

Most applications change nothing.
Each of these asks for a change where it applies:

- **An enqueue's `IdempotencyKeyFor` is removed**, from the options of an enqueue and from `JobRequestBuilder`.
  It stored the job's name, a colon and the key it was given, and nothing at the call showed that.
  Write the whole key with `IdempotencyKey`: where the job `send-invoice` was enqueued with `o.IdempotencyKeyFor(invoice.Number)`, write `o.IdempotencyKey($"send-invoice:{invoice.Number}")`, with the job's name in lower case, as it is stored.
  That is the string the removed call stored where the key it was given has no space in front of it, so a job enqueued before the upgrade is still found by its key.
  The removed call trimmed the key before it put the name in front, and the new line trims only the whole: where a key can come with a space in front, trim it first, or write `o.IdempotencyKey(IdempotencyKey.ForDefinition("send-invoice", invoice.Number))`, which composes exactly what the removed call did.
  The removed call also refused an empty key, and the new line stores `send-invoice:` for every one: where an id can be missing, check it first, or use that helper, which refuses it as before.
  A step's `step.IdempotencyKeyFor(...)` is another member and stays, as do the helpers of `IdempotencyKey`.
- **`MinConcurrentExecutors` is removed, and a worker runs `MaxConcurrentExecutors` handlers at once from its first job.**
  Since 1.0.0 a worker started with fewer executors and doubled them while that finished more work.
  The rule could add executors only at a claim, and a claim needs a free executor, so a worker whose handlers all waited on outside calls stood near its start count for minutes while jobs waited behind them, a short rush of work was over before the first doubling, and a worker took two settings to understand where one is enough.
  Delete the line that sets `MinConcurrentExecutors`: a worker that set both to one number keeps that count through `MaxConcurrentExecutors` alone, and one that set only `MaxConcurrentExecutors` runs that many from the start, where it grew toward it.
  A worker that set neither now runs sixteen executors per processor, from 32 to 256, from the start, where it began at four per processor, from 8 to 64, and kept more only while they finished more work.
  Handlers that compute rather than wait gain nothing from more executors than processors, so a worker of such handlers sets a number near the processor count.
  On SQLite one claim takes at most 64 jobs, whatever the count, because a larger claim costs more a job there.
  What a system the handlers call can take belongs on the job, as `ConcurrencyLimit` or `RateLimit` ([worker count and executor count](./operator-guide.md#worker-count-and-executor-count)).
- **A step or a get-or-set variable declared as `object` or `dynamic` no longer builds**, ACTA0163, whether the type is written out or inferred from the body.
  Stored JSON does not name the .NET type it was written from, so such a value came back as a `JsonElement`: for a step after a retry or a wait, and for a variable always.
  Declare the type the value has, or `JsonElement` for JSON of any shape ([ACTA0163](./diagnostics.md#acta0163)).
  The same rule refuses a step or a variable that stores a `JobHandle`, as a step whose body is a lone enqueue does (`step => jobs.EnqueueAsync(...)`): a handle cannot be read back, so such a job failed for good at its next entry.
  Await the call in a body that returns nothing, or return the handle's `JobRef`.
- **Two build warnings report more places**, and a project that treats warnings as errors stops building where one fires.
  ACTA0158 warned of a step whose name is the same on every pass of a loop, and now warns of a sleep and a signal wait as well: under one name only the first pass sleeps, and every later pass gets the first wait's answer at once ([ACTA0158](./diagnostics.md#acta0158)).
  ACTA0162 warned of a durable wait written in `Task.WhenAny`, and now follows the wait into a local that is raced however the wait was put there, by an assignment after its declaration as by its initializer, into a list or an array and its `Add`, and into a `Select` over children ([ACTA0162](./diagnostics.md#acta0162)).
  What they report is meant to be a handler that does not do what it reads as, and each rule's page says what it follows and what it leaves alone.
- **A class that implements `IJobs` adds the members this release adds**: `CreateRequest` in its three forms, `GetProgressOrDefaultAsync<T>` and `TryGetProgressAsync<T>`, each with its signature under Additions.
  That is a decorator or a fake written by hand; a mock that a library generates needs nothing.
- **A host in which nothing else asks for a later SQL Server driver resolves `Microsoft.Data.SqlClient` 6.1.8**, where 1.0.2 brought 7.1.2.
  The packages now declare, as minimums, the lowest version of each dependency that the suites pass on with no known advisory, so that adding Acta raises an application's versions as little as it can: `Microsoft.Data.SqlClient` 6.1.8, `Microsoft.Extensions.*` 10.0.0 and Cronos 0.12.0 ([dependency minimums](./compatibility-and-support.md#dependency-minimums)).
  NuGet gives an application the lowest version that satisfies everything in its graph, so where nothing else asks for more it resolves these lower than under 1.0.2, and driver 6.1 brings `Azure.Core`, `Azure.Identity` and `Microsoft.Identity.Client` with it.
  To stay on driver 7.1, or to take 8.0, reference `Microsoft.Data.SqlClient` in the application: the SQL Server provider is tested on majors 6, 7 and 8.
  Driver 8.0.0 brings `Microsoft.Bcl.Cryptography` 10.0.15, against which an advisory stands (GHSA-jhxf-6qff-p2jg), so a host that takes it references 10.0.16 beside it, as this repository does.
  Reference any of these packages yourself where your own code calls a member that only a later version has, as it may of Cronos 0.13.

A fix can be noticed where nothing is asked for, and the sections below say what each of these sees:

- A handler that catches `StepFailedException` around an at-most-once step, a step or a variable whose type Acta's JSON serializer has no metadata for, a cron expression with an `H` or with a lone `L` as its day of week, and a test that forces a deadline with `Acta.Testing`: each under "Fixes that change what a defect did".
- A `[Job]` whose `MaxAttempts` is above 32767, or whose `ExecutionTimeout` is zero or over about 24 days: the build refuses it, ACTA0105, where a deploy or a start of its namespace refused it before, so a project that only declares such a job stops building.
- A script that reads what `jobs restart` or `jobs debug` writes: both write one more line on stderr for a job with failed at-most-once steps, and one for a job with more steps than its explanation holds, under `--json` as well.
- A monitor that counts statements or reads the workers' log: an idle worker polls about a tenth more often, the line for a job handed back for want of a handler gives another figure, a worker no longer logs `changed its executors` and its start line gives one executor count, and the warning for a driver major the provider was not run on no longer comes for SQL Server drivers 6 and 8 and reads differently.
- A SQL Server host: `ctx.ResetStateAsync` can throw `SqlException` 51205 where it was silent, once the tries `DeadlockRetryAttempts` allows are used up, which is at once where it is set to 1.
- A host that sends requests on to another ledger: a `#` in such a request's target is refused with 400.
- Code or an alert that matches the text of an exception: a deploy refused under `ContractDriftMode.Fail`, a payload format with no serializer and a sleep refused because another is pending each say more than they did, and a start in a namespace nothing was deployed in and a schema that is not provisioned read differently, as do the worker's log line for a failed at-most-once step and a job's explanation.
Upgrade every Acta package together, as 1.0.2 requires: a host refuses to start on a provider package of another version than `Acta`.
An application on 1.0.1 reads [what 1.0.2 asks](#102) first.
One on 1.0.0 reads [what 1.0.1 asks](#101) as well, and before the upgrade, because it concerns steps that are in flight.

### Fixes that change what a defect did

A fix changes what the defect did, and code, a test or an alert can have come to expect the defect.
These are the fixes that application code or a test is most likely to notice, each with what it sees now; the rest are under Fixes.

- An at-most-once step stays started when its unknown outcome arrives inside another exception.
  A body that threw `OutcomeUnknownException`, or let out the `StepInterruptedException` of a step inside it, left its step started only when that exception came out bare.
  Inside another exception, a client library's own error or one of an `AggregateException`, it was recorded as an ordinary failure, and a restart ran the body again although nobody knew whether its effect had happened.
  Acta now looks through all that the body throws: an inner exception at any depth, and every exception an aggregate holds ([at-most-once steps](./developer-guide.md#at-most-once-steps)).
  What the body does not throw is not seen, as the second fault of an awaited `Task.WhenAll`.
  A cancellation of the attempt that comes out of the body is not searched either: it ends the attempt, and the step stays started as after any lost attempt.
  Where one is found, the step's call throws `StepInterruptedException`, which names it and keeps what the body threw as its inner exception, where 1.0.2 threw `StepFailedException`.
  Where a handler catches `StepFailedException` around such a step to reconcile or compensate, add a catch for `StepInterruptedException`.
  Uncaught, it fails the job at once with the reason `step-interrupted`, as a bare one always did, where the wrapped one failed it with `non-retryable-exception`.
  On a `Permanent` job that stops the job, where 1.0.2 failed the firing and left the job `Idle` for its next one.
  `acta.steps` counts such a step as `interrupted` where it counted `failed`, and the worker's warning for a failed at-most-once step is no longer logged for it.
  Left uncaught, it is logged with the worker's warning for an unhandled step interruption, where it was logged as a handler that threw, and the execution's span holds the error without an exception event.
  A wrapped unknown outcome that a worker of 1.0.2 or earlier recorded, before the upgrade or during the rolling deploy, is stored `Failed`, and a restart runs it again: reconcile such a step before restarting its job.
  An unknown outcome that shared state throws again in another job, as an open circuit breaker does with the exception that opened it, now leaves that job's step started as well.
- A step whose result type has no JSON metadata is refused before its body runs.
  Where Acta's JSON serializer has no metadata for a step's result type, as under Native AOT or with reflection off for a type that no registered `JsonSerializerContext` holds, the body ran and its result then failed to serialize: the effect had happened and its result was lost.
  A host with reflection is in that place only when it builds Acta's JSON serializer from options of its own whose resolver leaves the type out, as options that resolve types from a context alone do.
  An at-most-once step was left started, so a restart could not run it again.
  The factory of `GetOrSetVariableAsync` ran the same way.
  The guide requires a host without reflection to put each such type into its context, and says that a step's or a variable's type is checked when first used.
  That check now comes at the call, where it came with the first value: the serializer is asked for the type first, and the body or the factory is not run when it has no metadata.
  The step's call throws `StepFailedException` and the variable's `NotSupportedException`, each naming the type.
  Uncaught, either fails the job at once, and on a `Permanent` job its firing, which leaves the job `Idle` for its next one.
  An at-most-once step records that failure, so it ends `Failed`, and a restart runs it once the type is in the `JsonSerializerContext` the host registers with `UseJsonPayloads`.
  For that step the worker now logs its warning for a failed at-most-once step.
  An ordinary step that stores its start, with `recordStart: true`, has stored it by then and stays `pending` though its body did not run, and a refused step makes no span.
  A host that left such a type out of its context sees one difference: a step that declares the type and whose body never returned a value, because each time it returned null, threw, or ended the attempt with a wait or another control call, ran in 1.0.2 and is refused now, and so is a variable whose factory only ever returned null, threw or ended the attempt.
  Add the type to the context.
  A type whose metadata cannot be built at all, as one with two properties of the same JSON name, is not refused: its body runs, and the serializer refuses a value of it afterwards, as in 1.0.2.
  A step or a get-or-set variable declared as `object` is another matter, whatever metadata the host has for `object`: the build refuses that declaration now, ACTA0163, as said above.
  A JSON serializer the host registered in place of Acta's cannot be asked and is trusted.
- An `H` in a cron expression is refused as any expression that does not parse.
  Cronos, which parses the expression, refuses an `H` given no seed with an exception of its own, `MissingSeedException`, which the callers that turn a format error into theirs did not catch.
  `AddSchedule`, a host start, a deploy and a schedule upsert let it out, and the HTTP upsert answered 500.
  Nothing was stored.
  An `H` in a `[Schedule]` attribute was and is refused at build, so a host start and a deploy meet one only in a manifest written by hand.
  Each path now answers what it answers for any cron that does not parse: `ArgumentException` from `AddSchedule` and the upsert, `InvalidOperationException` at a host start or a deploy, 400 over HTTP and exit code 64 from the CLI's schedule upsert.
  Where code caught `MissingSeedException` there, catch those.
  Acta passes no seed, so an `H` is not accepted ([scheduling](./scheduling.md)).
- The build takes every cron expression the runtime takes.
  The build checks a `[Schedule]` cron by rules of its own, since an analyzer cannot call the parser the runtime uses, and those rules were narrower than the parser.
  A cron the host would have run was a build error, ACTA0122: `l` and `w` in lower case, where the grammar ignores case; the weekday nearest a day counted back from the month's end, as in `L-5W`, and `L-0`; and a `?` outside the two day fields, where it reads as `*` as well.
  Each builds now.
  One form goes the other way: a lone `L` as the day of week built, and the host then refused the schedule when it started.
  It is a build error now, ACTA0122, so the build says what the host said.
  A test tries every form of a field in every field, and a form the runtime takes and the build refuses fails it.
- `Acta.Testing` forces a deadline by the database's clock.
  `ForceTimerDueAsync`, `ForceWaitTimeoutDueAsync`, `ForceGroupWaitTimeoutDueAsync`, and `ForceDueAsync` on a parked job, read the machine's clock twice, once for the deadline and once for the job's due time.
  Recovery and resume know the signal or child wait a job is parked on by the two being equal, so a test that lost an attempt right after a forced timeout saw the job charged a failure, where a real timeout costs it nothing.
  Each now reads the database's clock once and writes that one instant to both, so such a test sees the attempt uncharged.
  `ForceJobDueAsync` and `ExpireExecutionLeaseAsync` read the database's clock as well: a machine clock more than a minute ahead of the database's left a forced job not yet due, and one more than five minutes ahead left an expired lease live.

### Additions

- `jobs.CreateRequest(...)` answers the request a typed enqueue writes, so a batch no longer names its jobs by strings and serializes their inputs by hand.
  It takes an input or a job's generated call, with the options callback an enqueue takes, serializes the input with the registered serializer and makes no database call: `var requests = orders.Select(order => jobs.CreateRequest(new ShipOrder(order.Id), o => o.IdempotencyKey($"ship-order:{order.Id}"))).ToList();`, then `await jobs.EnqueueJobsAsync(requests)`.
  A request names no ledger and no transaction, so one list serves a batch, a batch in the caller's transaction and a peer ledger ([enqueue a batch](./developer-guide.md#enqueue-a-batch)).
- `jobs.GetProgressOrDefaultAsync<T>(jobRef)` reads, as its type, what a handler reported with `ctx.SetProgressAsync`, and is how a caller reads a running job.
  `TryGetProgressAsync<T>` also says whether anything was reported, which tells a reported 0 from none.
- The members an implementation of `IJobs` adds:

  ```csharp
  EnqueueJobRequest CreateRequest<TInput>(TInput input, Action<JobEnqueueOptionsBuilder>? configure = null)
      where TInput : notnull;
  EnqueueJobRequest CreateRequest<TInput>(JobCall<TInput> job, Action<JobEnqueueOptionsBuilder>? configure = null)
      where TInput : notnull;
  EnqueueJobRequest CreateRequest<TInput, TResult>(JobCall<TInput, TResult> job, Action<JobEnqueueOptionsBuilder>? configure = null)
      where TInput : notnull where TResult : notnull;
  Task<T?> GetProgressOrDefaultAsync<T>(JobLookup job, CancellationToken ct = default);
  Task<(bool Found, T? Value)> TryGetProgressAsync<T>(JobLookup job, CancellationToken ct = default);
  ```
- `Backoff.DelayFor(attempt)` answers the delay a backoff curve gives an attempt, the one an automatic retry on that curve waits.
  A handler that asks an outside system again until it is ready slows down in one line, and charges no failure: `await ctx.RescheduleAsync(Poll.DelayFor(ctx.ExecutionNumber), "export not ready");`.
  The execution number counts every claim of the job, a resume after a wait among them, and on a `Permanent` job it never goes back to one, so the guide shows how such a job counts the polls of each firing ([polling until something is ready](./developer-guide.md#polling-until-something-is-ready)).
  The delays of the automatic retry are unchanged.
- An upgrade from the previous release is proven before a release, in both directions and on every provider.
  `tests/UpgradeProof` builds one small application twice from packages alone: on the previous release from nuget.org, and on what the tree packs.
  One process at a time, the previous release stops with work in flight, and the packed build deploys over it and finishes that work.
  A step that lost its attempt sends the same idempotency key again, a finished step's typed result is read back after a signal wait and its body does not run again, a started at-most-once step ends interrupted, and the deploy changes no stored definition.
  The previous release then starts again on that database: its deploy changes nothing, and it runs one more job.
  On PostgreSQL and SQL Server both are also at work on one database: each claims jobs the other enqueued, and each worker is killed inside its jobs and the other finishes them under the same step keys.
  Two versions at work on one server database are still run by hand as well ([the candidate](../CONTRIBUTING.md#the-candidate)).
- The developer guide shows how a job that does the same work period after period goes on as a new job each time: a database step enqueues the next job as the handler's last line, in one transaction with its own record ([continuing as a new job](./developer-guide.md#continuing-as-a-new-job)).
- The developer guide shows how an endpoint refuses an idempotency key that is sent again with another input: an enqueue whose key a job holds answers that job and drops its own input, so the endpoint compares the two ([same key, different input](./developer-guide.md#same-key-different-input)).
- The developer guide states the tenant rule for idempotency keys in both directions.
  An enqueue for one tenant whose key another tenant's job holds is refused, and where one side has no tenant the key matches, so `IdempotencyKey.ForTenant` is what keeps a tenant's keys apart.
  A conformance theory now pins the side with no tenant for a batch enqueue, which only the single enqueue had.
- The known limitations name two more.
  Every run of a handler after the job's first reads all the job's steps at its first step call.
  An outbox row delivered again after its job was purged can become a new job, so the definitions an outbox targets take a `Retention` well past any stop of the relay.
- The support page cites a benchmark the project did not run: the authors of BackWave, another .NET job library, measured .NET job libraries on their own machine with their own public harness, Acta among them ([evidence behind the claims](./compatibility-and-support.md#evidence-behind-the-claims)).
  The page says what that run found and what it does not test, and repeats no figure from it, because the results are theirs and can be rerun.
- Acta Verify's endurance scenario judges storage.
  It asked whether a workload that makes every durable write keeps a flat backlog and a bounded p99, and reported dead rows and log size without judging them.
  It now writes a limit for each database, on the dead rows of the trial's schema on PostgreSQL, the used transaction log on SQL Server and the `-wal` file on SQLite, and a trial that held its rate fails when its storage grew past the limit or could not be read.
  PostgreSQL's WAL bytes stay a reported figure.
  The scenario's file is part of the hash of Acta Verify's written standard, so a plan that 1.0.2's build wrote is replayed with that build.
  The A/B suite also climbs one hot concurrency key.
- Each package carries a software bill of materials, as SPDX 2.2 under `_manifest/`, written when the package is packed.
  No package gains a dependency for it, and the dashboard's lists the npm packages in its bundle.
- CI runs the fast tests and the SQL Server suite on the declared minimums before anything is published, and the package smoke test checks every minimum a package declares.
- The fast gate compiles the programs a newcomer pastes: the first-run program of the README, `llms.txt` and the start page, the start page's PostgreSQL and SQL Server programs, and the console program of the first-job guide, each as the project its page has the reader create.
- The operator guide gains two sections: what a shorter heartbeat buys and costs in recovery time ([heartbeat and recovery time](./operator-guide.md#heartbeat-and-recovery-time)), and where Acta's migrations run beside an application's own ([beside EF Core migrations](./operator-guide.md#beside-ef-core-migrations)).
- The developer guide shows a payload codec that encrypts ([an encrypting codec](./developer-guide.md#an-encrypting-codec)), and `llms.txt` carries the same class.
  It is AES-GCM over JSON with the key's id in front, so a rotated key still reads the jobs stored under an older one, and the section names what such a codec does not cover.
- The release checklist reads a patch release against the rule above.
  The approved API file sees only signatures, so the checklist names what is read in the diff beside it: defaults, analyzer rules, dependency versions, interface members, CLI output, metric names and log fields.
- Dependabot now watches the dashboard's npm packages and proposes their updates weekly as one pull request.
  NuGet versions stay out of it: the version a package ships with is the floor every application inherits, so raising one is a decision of its own.

### Fixes

- A worker claims once for handlers that end together.
  When several handlers ended at about the same moment, their executors came free one after another within a fraction of a millisecond, and the worker claimed for the first few at once and for the rest one database round trip later, so most of the next jobs started a round trip later than they could.
  A worker now waits that moment for the executors that are coming free and claims for them together.
  It claimed that way before 1.0.0-rc.17, so every 1.0 release has the delay; jobs whose handlers take about the same time, drained from a backlog, gain the most.
- The workers of a namespace no longer poll in step.
  An idle worker slept exactly `SafetyPollInterval` between two polls, so workers that once polled at the same moment went on doing so, in the project's measurement for minutes, and a job enqueued by another process then waited as long as with one worker.
  An idle worker now sleeps between four fifths of the interval and the whole of it, drawn anew each time, so the interval is still the longest wait for a poll, and workers that poll together drift apart within seconds.
  That is about a tenth more idle polls from each worker, each a claim that finds nothing, and a host that wants fewer raises `SafetyPollInterval`.
  There is no setting for it, and the schedule admitter's sleep and the shorter sleep before a job that is due sooner are as before.
- The log line for a job handed back because its worker has no handler for it reports when the job is due again.
  It gave the safety-poll interval, and the job is due after that interval rounded up to whole seconds, so with an interval under a second the line said 100 ms where it was one second.
- A deploy refused for contract drift says what drifted.
  Under `ContractDriftMode.Fail` the exception named the namespace and the job and listed three things that might have happened, where the warning and the dry run named the step.
  It now says, for each job it refuses and in their words: the changed type or format, each name removed and added, each step whose guard was weakened.
- The build refuses a `MaxAttempts` the host refused at its start.
  `[Job(MaxAttempts = int.MaxValue)]` built, and the host then failed to start, because the count is from 1 to 32767.
  ACTA0105 now reports a constant outside that range, and its message for a `Backoff` that does not parse shows both forms, one delay and a curve.
  It reports an `ExecutionTimeout` of zero or of more than 2,147,483 seconds, about 24 days, as well, which built and stopped the host in the same way; a positive one under a second counts as one second.
  No value of `MaxAttempts` means retries without end: a job that must outlast an outage catches the other system's exception and reschedules, which charges no failure, and `llms.txt` shows the lines.
- A handler declared twice no longer breaks the generator.
  A file copied into a project declares its handlers a second time, and the generator of durable names then failed with CS8785 beside the compiler's own errors.
  It now writes one file for the copies, and the build shows the duplicate.
- Two refusals say what to do.
  A job whose payload format has no serializer was told to register one with a call no text teaches, and is now pointed at `j.AddPayloadSerializer<T>()`.
  A sleep refused because another sleep of the job is still pending says that the earlier one is called first.
- `MigrateOnStartup` is no longer called a development setting.
  Its comment and every first-run sample said "development only", while `llms.txt` allowed an application that owns its SQLite file.
  Whether an application sets it depends on whether its database login may run DDL and on how its organisation applies migrations.
  The texts now say that, with what the code does under it: such a start records no version, so in a namespace no `jobs migrate` or `jobs deploy` has deployed every start writes its own build's definitions.
  The start page's prompts, two how-tos and two exception messages said "development" as well, and say the same now.
- `llms.txt` and the XML documentation say what a reader with only the packages had to find out.
  Coding agents that built applications from the packages alone went into the assemblies and the database for facts the texts did not hold, and a few sentences were not so.
  Added, among others: how to keep trying while another system is down; the call that sets an option; what sets how many handlers a worker runs at once; what Acta sets on a SQLite file, and that a database step and a transaction of the application's wait outside its write queue; what a deploy compares; the restart and cancel calls and their answers; calendar definitions; what a cron does on the night the clocks change.
  Corrected: which idempotency keys are refused and how, what a payload format covers, the burst of a rate, and when a `throw` is owed after a call that ends the attempt.
  One correction matters more than the rest: `llms.txt` advised a permanent job to write a watermark after `ctx.ResetStateAsync`, and a process that died between the two lost it, so the job started over from nothing.
  It now says to keep such a value where the reset does not reach, in a row of the application's own written in a database step before the reset, or to name the steps by the fire and not reset.
- On SQL Server `ctx.ResetStateAsync` no longer leaves behind a signal the handler has read, or the latch of a child it has waited for.
  A completion reads the signal or the latch its attempt waited for under a lock, and on SQL Server it did so before it knew whether that attempt still held the job.
  So a completion that a worker sent again after a lost answer, or late after a stall, for an attempt the job had left held it until its own write ended, and a reset by the job's current attempt in that time passed it.
  The job's next wait under that name was then answered at once, with the value the handler had already read.
  The reset now takes the lock of each signal and child latch the job holds as it starts, before it locks the job, as clearing a signal does, so it waits for such a completion and then deletes them.
  It took a lost answer or a stalled worker and a reset while that completion was still open; reading the wait model against the SQL Server routine found it, and a conformance test now stages it.
  PostgreSQL's completion reads the signal only for an attempt that still holds the job, and SQLite runs one writer, so neither was affected.
  The change is in a statement the package runs and in no installed routine, so there is nothing to apply.
  The reset reads those names before it holds the job, so a signal raised, or a child's latch stored, between that read and the job's lock was not among them.
  It now looks again once it holds the job, and where it finds one it did not lock it starts over, as an operation chosen as a deadlock victim does, for as many tries as `DeadlockRetryAttempts` allows.
  Where every try finds a new one, the reset throws `SqlException` 51205 and clears nothing, and the attempt fails as with any exception a handler lets out; a host that set `DeadlockRetryAttempts` to 1 has no second try.
  A worker still on 1.0.2 resets as before, so the fix holds once every worker runs 1.1.0.
- A restart from the dashboard or the CLI says which failed at-most-once steps it will run again.
  A restart clears a job's failed at-most-once steps, so their bodies run again, and neither the dashboard's confirmation nor the CLI's restart said so; only the job's explanation and the operator guide did.
  The dashboard's restart confirmation now names each failed step among the steps the page's explanation holds, on a permanent job's Reset as well, and says so when older steps were not checked.
  A screen reader reads the warning together with the dialog's text.
  A finished job's page does not read the job again on its own, so its confirmation can name the steps of an older reading.
  The dashboard therefore sends a restart with the version the page showed when the confirmation opened: a job whose version moved since, as one that somebody else restarted, is not restarted, and the page says so and reads the job again.
  What the job page's main button did is now said beside the job's state, where the Actions menu's results already are, so it is still there when the page puts another control in the button's place.
  `jobs restart`, and the restart inside `jobs debug`, write the names once the restart applied: `Failed at-most-once steps will run again: "charge-card".`
  That line is new on stderr, under `--json` too; stdout and the exit code are as before, and when the read of the steps fails, the restart goes on without the line.
  The CLI reads the job's newest steps, as the dashboard does, and says so on a line of its own when older ones were not checked.
  The answer to `POST /jobs/{jobRef}/restart` names none, so its caller reads the job's steps first ([restarting a job](./operator-guide.md#an-operator-restarts-a-failed-or-cancelled-job)).
  The job's explanation now also says that a restart leaves an interrupted step alone, and that a started step runs again unless its call says at most once.
  The same sentences appear in `jobs explain` and in the HTTP answers that carry a step's explanation.
- A `#` in the target of a request that a host sends on to another ledger is refused with 400.
  A host sends such a request on with its target as written, and a `#` there ends the request at that point, so the ledger would have received a shorter path or query than the one the host matched and checked.
  Only the server's own refusal of the character stood in the way.
  An escaped `%23` is sent on byte for byte, as before.
- A payload that a host serves from another ledger keeps `X-Content-Type-Options: nosniff`.
  The host set the header on a stored payload of its own ledger, because the bytes are the application's and can be markup, and a payload it sent on from another ledger arrived without it.
- The manifest generator no longer runs again on an unrelated edit.
  Its model of a job held the compiler's symbols, which are equal only within one compilation, so any edit in a project generated the manifest again, and the cached model kept the old compilation in memory.
  The model now holds names and values, and what it generates did not change with it.
  An edit in a job's own file still generates the manifest again, because a `#pragma` silences only a diagnostic that keeps its real place in the source, and so does an edit in a file that declares a payload format, or one that moves a `[JobNamespace]` or a type named `...Jobs` or `...Manifest`.
- The `failed` step status and the worker's log line for a failed at-most-once step said that such a step does not run again.
  Both now say that no retry runs it and a restart of the job does.
  The status's description stands in the code reference and in both OpenAPI documents; the code itself and the log line's fields are unchanged.
- Acta Verify's report prints a command that makes its run again.
  A run of as many scenarios as its suite holds was printed as the whole suite, whichever scenarios they were, the databases were printed in display order, and the command of a run on the Compose servers or on a server of the operator's own read like that of a run on owned containers.
  The suite is now named only when the run's scenarios are the suite's, the databases keep the order they ran in, `--use-compose-servers` is printed, and a run on an external server says that `ACTA_VERIFY_PG` was set, never its value.
- Acta Verify records a WAL figure it could not read as missing.
  A failed read of `pg_stat_wal` was recorded as zero bytes, so a PostgreSQL server without that view looked like one that had written no WAL.
  A failed read of SQL Server's log figure was recorded as zero as well, and the figure's description in the evidence now says what each database gives.
- Texts the code did not bear out are corrected.
  The XML documentation of `RateLimit` gave a looser bound than the meter holds, and now gives the guide's: at a rate of R a second, any T seconds hold at most R*T+B starts, B being one second's worth of the rate and at least one.
  The developer guide, the known limitations and `llms.txt` said that an at-most-once step never repeats: it never repeats on a retry or after a crash, and an operator's restart runs one again that failed outright.
  The support page said that `schema-upgrade` applies an additive migration until a second 1.x release exists, and says now that the migration is written for the scenario and is not one a release shipped.
  The dashboard's architecture page described a layout that was never built, and now describes the source as it is.
  `CONTRIBUTING.md` says how many connections a PostgreSQL server of your own needs for the conformance suites.
- The dashboard's signal form keeps keyboard focus.
  The form stands in its opener's place, so opening it, cancelling it and sending from it each took away the control that held focus, and focus fell to the page body: a keyboard user started again from the top of the page.
  Focus now moves with each change: into the signal name when the form opens, and back to the opener on Cancel.
  A send from the Actions menu gives it back to the opener, and a send from beside the state moves it to the state block, which says what the signal did.
  While a send is under way the opener is busy and no longer disabled, since a disabled button cannot hold focus, and it opens no second form.

### Known, not fixed in this release

On SQL Server a claim can take jobs of a lower priority while higher ones are due ([Ordering](./known-limitations.md#ordering)).
The defect is in every release since 1.0.0, and this release's own test run found it.
Its fix is written and changes the claim routine, which is a migration, and this release ships none, so it comes with the next minor release.
On SQL Server 2022 or later with Query Store on, an operator can pin the order today with a hint ([A lower priority runs first on SQL Server](./operator-guide.md#a-lower-priority-runs-first-on-sql-server)).

A wait for a child that finished before a state reset is not answered at once ([known limitations](./known-limitations.md)).
`ctx.ResetStateAsync` clears the outcome the job held of the child, and the recovery pass gives it back, once a lease, so a wait with a shorter bound can report a timeout for a child that succeeded.
It has been so since 1.0.0, and its fix belongs in the wait routine, which is a migration, so it too comes with the next minor release.

On SQLite a database step waits for the file's write lock outside the queue that Acta's other writes take turns in, so when hundreds of handlers reach one in the same second it can take seconds ([known limitations](./known-limitations.md)).
It has been so since 1.0.0; putting the step into the queue is planned for the next minor release.

### Evidence

The engine was certified with one Acta Verify release run on PostgreSQL, SQL Server, and SQLite, on `a703753af`, reported in [`docs/reference/benchmark.md`](./reference/benchmark.md) and on [useacta.net/benchmark](https://useacta.net/benchmark).
The commits after it change the guides, `CONTRIBUTING.md`, the site and these notes, and nothing the engine or Acta Verify runs.

- **Result.** PASS in 4 h 45 min: every correctness, fault, and chaos scenario on every database, and every trial's ledger.
  Of the suite's 396 cases, 377 passed, and the other 19 do not apply to their database, each for a written reason.
  The verdict rests on correctness alone; the speeds below are measurements of this machine.
- **Chaos certification.** On the shipped lease timings, 1,000,000 jobs on PostgreSQL and on SQL Server with a worker killed every 5 s: 84 busy kills reclaimed on PostgreSQL and 81 on SQL Server.
  SQLite passed at 10,000 jobs, with 30 busy kills reclaimed.
- **Throughput.** Four PostgreSQL workers polling completed 38,100 fully executed, durably completed jobs per second for 120 s, with p99 931 ms.
  One worker, woken in process, completed 25,202 a second with p99 1.1 s.
  SQL Server completed 17,168 a second on four workers (p99 1.5 s) and 18,700 on one (p99 137 ms); SQLite completed 562 on one worker with p99 74 ms.
  Eight workers over four namespaces completed 36,252 a second on PostgreSQL and 17,344 on SQL Server.
  PostgreSQL's figures on one worker and over four namespaces are the highest rate held for 120 s, below a rate that held for 60 s and missed at 120; each other figure held for 120 s at the highest rate that had held for 60 s.
- **Drain.** Eight workers over two namespaces drained a backlog of 1,000,000 jobs at 121,578 a second on PostgreSQL and 76,552 on SQL Server (the steady rate on the database clock); one SQLite worker drained 100,000 at 7,003.
  Over four namespaces the eight drained at 128,407 on PostgreSQL and 106,216 on SQL Server.
- **Compared with 1.0.2.** The benchmark's servers moved to another drive between the two runs, and `acta-verify compare` sets side by side only runs of one machine and one drive, so the two reports were read side by side by hand.
  Of the 103 final readings the two share, 67 were within a tenth of each other, 27 read faster and 9 slower.
  Each of the nine was then run again on both builds in strict alternation, at least three times a build: eight read level or faster, and one, PostgreSQL's one-worker drain, stayed uneven.
  SQL Server's ten children and a join on two workers read p99 6.3 s against 266 ms, from the deadlock named below; run alone it read 223 to 268 ms against 225 to 243.
  PostgreSQL's drain on two workers in one namespace read 55,130 a second against 69,571.
  On this machine a PostgreSQL drain reads in one of two bands, whichever build runs: in eight alternating runs a build it read 53,000 to 54,900 five times and about 85,600 three times, against 47,700 to 48,700 five times and about 77,400 three times for 1.0.2.
  PostgreSQL's one-worker drain read 44,050 a second against 58,954, and in 18 alternating runs a build it read 61,100 to 70,000 three times, 52,300 to 55,900 three times and 41,100 to 43,400 twelve times, where 1.0.2 read 58,700 to 65,700 ten times and 38,500 to 47,500 eight times.
  On either build that rate follows the drive: every run above 58,000 had the drive probe beside it at 0.07 to 0.31 ms a write, and every run under 48,000 at 0.33 ms or more.
  This release's runs met the slower drive more often, so their mean is 48,200 a second against 53,400, and at the drive's fastest readings they read 68,500 and 70,000 against 64,100 to 65,700.
  That row is given as read: it is not shown to be level.
  PostgreSQL's mixed payloads read p99 338 ms against 60 and then 58 to 61 on both builds.
  Four p99s read 5 to 9 ms higher, and a fifth, SQLite's enqueue in batches of 1,000, which is a backlog measured in seconds, read a fifth higher; all five read level when run again.
  The four are SQL Server's payloads of 4 KB and its one executor, PostgreSQL's parked work alongside, and SQLite's three persisted steps.
  Faster: PostgreSQL on four workers, 38,100 a second against 34,600; its drains on two workers (100,058 against 82,310), on four (114,106 against 71,617) and on eight in one namespace (76,314 against 62,061); SQL Server over four namespaces, 17,344 against 14,994, its drains on two workers, on four and on eight in one namespace by 13 to 16%, and its one worker's p99 at 18,700 a second, 137 ms against 1.6 s; and fourteen of SQLite's p99s, among them the sustained rate's (74 ms against 122) and the payloads of 64 KB (21 ms against 101).
- **One deadlock.** In the release run SQL Server counted one deadlock, in ten children and a join on two workers at 200 parents a second.
  Nothing completed for about seven seconds, the victim was retried, and the trial and its ledger passed.
  It did not happen again in 17 runs of that scenario alone, nor in one run of SQL Server's performance scenarios in the release run's order, each watched for the server's deadlock report, so which statements met is not known.
  1.0.2's run and three runs of that scenario on 1.0.2 counted none.
- **Gates.** All on `a703753af`: the Release build, the formatter, the generated-file check with `--release`, the fast suite (5,331 passed, 3 skipped), Verify's own tests, the three conformance suites (PostgreSQL 2,234 passed and 3 skipped, SQL Server 2,217 and 4, SQLite 2,043 and 126), the EF Core suite, the how-tos' tests, every runnable how-to, the SQL Server suite with read committed snapshot off, the fast suite and the SQL Server suite on the dependency floors, the Native AOT publish, the package smoke test, and the dashboard's unit, build, size and browser smoke checks.
  The SQL Server suite also passed on driver 7.1.2, the major that 1.0 hosts carry.
  The formatter, the generated-file check and the fast suite passed again on the tag commit's tree.
- **Upgrade from 1.0.2.** The upgrade proof passed on SQLite, PostgreSQL and SQL Server: the packed build applied nothing to a database the published 1.0.2 made, finished the work 1.0.2 left in flight, and 1.0.2 then started again on that database and ran one more job.
  On PostgreSQL and SQL Server the two were also at work on one database, each claiming jobs the other enqueued and each finishing the jobs of the other's killed worker.
- **CockroachDB and YugabyteDB.** The PostgreSQL conformance suite passed on one-node CockroachDB, 2,201 tests with 36 skipped, and on one-node YugabyteDB, 2,214 with 23 skipped, each on a server made for the run.
  On three nodes of each, a member was stopped while its jobs ran, twice, and the surviving nodes finished the work; failure and success stamps written through different nodes kept their order in all 60 pairs.
- **Models.** The lease, the wait and the step are modelled in TLA+ under `tests/TlaModels`, and every configuration reported what its expected result says.
  No model changed in this release.
- **useacta.net.** The homepage states 38,100 fully executed, durably completed jobs per second on four PostgreSQL workers.
  The benchmark report is a page of the site.
- **Not done for this release.** The dashboard's manual accessibility pass (keyboard, a screen reader, zoom).
  The conformance suites on the other PostgreSQL and SQL Server versions, and the suites on the .NET 11 runtime, run in GitHub's checks alone.
- **Release record.** The run's bundle is `20261226T211356514Z-67109f6253c546609986d021dd852988`, and the `result.json` line of its `checksums.sha256` is `e49528caedf1b78cf28560d51df74fa22ef519f70eca76b7f889be8d8842ef50`.
  The three-node run is `20261227T082802593Z-d6cb6bde7f7140d39bc7dc0e9e9f7181`, and its line is `50e2a84647a5dcd434257672b2feef024232b0b3918ac70403dee5a4c7ea0332`.
  Servers: PostgreSQL 18.6, SQL Server 2022 CU27 (16.0.4295.3), SQLite 3.54.0, CockroachDB 26.4.1, YugabyteDB 2026.1.3.1.
  GitHub's checks had not run on this release's commits when these notes were written: they run on the tag, and the packages are published only once every check the publish job waits for is green.

## 1.0.2

Tagged 2026-12-23.
1.0.2 asks again soon after a heartbeat the database did not answer, so a short outage aborts fewer running attempts, refuses a deploy that takes the at-most-once guard off a step, and stops a resumed job from holding every step result in memory.
A control exception that a catch wrapped, or that a handler blocked on, now fails the job at once.
The release changes no table, routine, view or persisted code and ships no migration, so a database that 1.0.1 provisioned runs 1.0.2 as it is.

### What a consumer must change

**Upgrade every Acta package together**: a host now refuses to start when a provider package it selects (`Acta.Postgres`, `Acta.SqlServer`, `Acta.Sqlite`), for its ledger, a peer ledger or an outbox source, is of another version than `Acta`, with an exception that names both.
A provider holds the SQL the engine runs and calls into it, so the two work only as the pair released together, yet a provider depends on its `Acta` version or a newer one, and a project that bumped one package ran a mix that nothing checked.
With this release such a mix would break at run time: a 1.0.1 provider has no SQL for the read a typed map now makes, and on SQL Server and SQLite its heartbeat could no longer renew a lease ([coexisting with your application's packages](./operator-guide.md#coexisting-with-your-applications-packages)).

**Under `ContractDriftMode.Fail`, deploy a build that drops `atMostOnce: true` from a step with `--force`, once the workers of the build that guards it have stopped and no job holds a start of that step it never recorded**: a deploy that proves the guard is lost is now refused, with nothing written.
A step row stores no guard: the running build's `atMostOnce` argument decides whether an attempt may start a step that an earlier attempt started and never recorded.
A build that dropped the argument deployed with one line in the report, and a job whose earlier attempt had started the step, running or waiting for its retry, could then run it a second time.
The guard counts as lost when the build calls the step unguarded where every stored call was guarded, or guards no call of it any more; the text report and the `namespace.deployed` event name such a step `weakened` where they said `guard`, and the JSON report keeps `"change":"guard"`.
A start that deploys under `MigrateOnStartup` throws `ContractDriftException` in place of starting, and under `Warn`, the default, the deploy goes through and logs a warning for each job, naming its steps.
The check cannot see everything: a guard the build could not read proves nothing and is reported only, `--force` deploys the drift it is given, and a worker of a build without the guard that is still running, or rolled back to, starts the step as its own build says ([contract drift](./operator-guide.md#contract-drift)).

**Await every wait, and let its control exception through**: an exception thrown around the control-flow exception of a wait, a sleep, a reschedule, a pause, `FailAsync` or `CancelAsync` now fails the job at once, with no retry.
The job ends `Failed` whatever the call asked for, and a permanent job returns to `Idle` for its next firing.
A catch, in a handler or in a behavior around it, that wrapped it (`throw new PlatformException("...", ex)`) made the attempt an unhandled failure, and the job retried, wrapped the same control again, and went on until its retry budget was spent.
A handler that blocks on a wait with `.Wait()` or `.Result` gets an `AggregateException` around the control and fails at once as well, where it spent a retry on every wait.
The stored message names the wrapper's type and the call it wrapped, and `ctx.EndsJob` answers true for such an exception.
Only an exception around a control that a call on the attempt's own context threw counts, so an exception a shared circuit breaker kept from another job is retried as before, and so is a real failure beside a suspended branch in one aggregate.
An exception of an Acta type, an `ActaException`, is not looked into.
Filter the catch, `catch (Exception ex) when (ex is not JobControlException)`, and await the call ([ACTA0151](./diagnostics.md#acta0151)).

**Give a wait its own timeout where a build treats warnings as errors**: `ACTA0162` is new and warns on `Task.WhenAny` over a durable wait, so a project that builds with `TreatWarningsAsErrors` stops building where it races one.
See Additions for what to write in its place.

**Write `Retention` where you wrote `JobRetention`**: a job's retention has one name now, the one the tables and `JobsOptions.Retention` already used, and no old name is kept.
On the attribute it is `[Job("send-digest", Retention = "7d")]`.
`JobDescriptor`, `DefinitionPolicyOverrides` and `GetDefinitionResponse` say `RetentionSeconds` where they said `JobRetentionSeconds`, and the definition read says `RetentionSecondsEffective` as well.
Over HTTP a definition is read with `retentionSeconds` and `retentionSecondsEffective`, and its overrides, read or sent, say `retentionSeconds`: a body that still says `jobRetentionSeconds` answers 400, with the new member beside it or without, and a client generated from an earlier OpenAPI document is generated again.
This is the one rename the HTTP API under `/v1` takes: from this release it only grows ([freeze policy](./compatibility-and-support.md#freeze-policy)).
Nothing stored changes, so no migration runs and workers of both releases share a database as before.
The one exception is your own: a value Acta stored for your code, a job input or result, a step result, a variable or a signal value, that holds a `DefinitionPolicyOverrides` or a `GetDefinitionResponse` names the member as its release did, and a worker of the other release cannot read it, so let such jobs finish before the upgrade.
Callers over HTTP do not mix: while hosts of both releases answer during a rolling deploy, or a dashboard reads a peer ledger of the other release through `UseApi`, the definition page shows no retention and a save of overrides answers 400, until both run this release.
An assembly built against an earlier release that names an old member fails when it loads or runs, a job that states `JobRetention`, through its generated manifest, and code that reads `JobRetentionSeconds` alike: rebuild it with the application, and upgrade `Acta.AspNetCore` and `Acta.Dashboard` with `Acta`, as the first entry asks.

### Additions

- `ACTA0162` warns at build when `Task.WhenAny` is given a durable wait of a job's context: `SleepAsync`, `SleepUntilAsync`, `WaitSignalAsync`, `WaitChildAsync`, `CallChildAsync`, `WaitChildrenAsync` or `MapAsync`.
  A wait that is still pending ends the attempt by throwing, so its task finishes at once, and the task the race hands back says nothing about what happened first: the job parks on that one wait, fails because the handler went on after it, or succeeds without having waited when the handler returns before the wait's call has come back.
  For a deadline give the wait its timeout, as in `WaitSignalAsync(name, timeout)`, and for the first of several events wait for one signal whose value says which happened.
  Only a wait written in the argument, alone or in an array or a collection expression, or held in a local that is declared with it and written nowhere else, is reported ([ACTA0162](./diagnostics.md#acta0162)).
- `acta.claims.duration` is a histogram of the time one claim call took, in milliseconds, tagged by namespace and by `from`: `head`, or `watermark` for a claim that starts where the full claim before it ended.
  A claim from the head passes the index entries earlier claims left until vacuum takes them, so it is the reading to watch while something holds PostgreSQL's vacuum back ([PostgreSQL vacuum health](./operator-guide.md#postgresql-vacuum-health)).
  A claim that failed records none.
- Acta Verify has the scenario that shows that effect, `drain-held-snapshot`: the one-worker drain on PostgreSQL while another session keeps a snapshot open from before the first claim.
  It runs by name and is in no suite.
- A deploy under `ContractDriftMode.Warn`, and a forced one, logs a warning that names each step that lost its at-most-once guard.
- `ctx.CreatedAtUtc` tells a handler when its job was created, by the database's clock, the same at every execution.
  A permanent job is one job across its firings, so there it is not when a firing came due; each entry of `ctx.TriggeringSchedules` carries that.
- Enqueueing the definition of a `Permanent` job is now a tested promise: it creates an ordinary job beside the permanent one and leaves the permanent job and its schedule as they were, which serves a one-off run with its own input ([trigger, pause, resume, and preview](./scheduling.md#trigger-pause-resume-and-preview)).

### Fixes

- A short database outage aborts fewer of the attempts a worker runs.
  A heartbeat the database did not answer waited a whole interval for the next one, and at the defaults an attempt cancels itself 112.5 seconds after its worker sent the last renewal the database answered, so two unanswered heartbeats in a row, 45 seconds apart, aborted the attempts that had been running since the last answered one and charged each job a failure.
  An unanswered heartbeat is now asked again within a quarter of the interval, about 11 seconds at the default, and the first one answered renews the worker's leases as any heartbeat does.
  Where a failing call returns at once, six asks in a row must now go unanswered to abort the attempts, an outage of over 56 seconds at the defaults.
  A call that hangs is not cut short, so the ask after it starts when it returns and fewer asks fit before the attempts cancel.
- A control-flow exception kept from another attempt and thrown as it is no longer decides this job.
  A handler that awaited a task another job's wait or `FailAsync` had ended, or rethrew an exception it had kept, was rescheduled, failed, cancelled, paused or parked as the other job had asked.
  The attempt now fails as from any error, with a message that names the call.
- An ordinary step no longer runs its body twice in one attempt after a record whose answer was lost.
  When the database stored a step's result and the answer did not arrive, a handler that caught the error and called the step again ran the body a second time.
  The second call now returns the stored result.
  When the first record left no row, the second call writes the step's row as it starts, so that row also names the execution that started it.
- A resumed job no longer holds every step result in memory.
  An execution after a job's first reads the job's step rows once and answers each recorded step from memory, up to a cap of 4 MiB of results.
  The cap was applied after the read, so every result was in memory at once whatever the cap said; it is now applied while the rows are read, and a result that does not fit is never kept.
  The same steps replay from memory as before.
- A project whose name is not a C# namespace builds.
  The generators write their types into the project's root namespace, which MSBuild takes from the project's name, so a project named `order-service` that sets no `RootNamespace` failed with an error in a generated file.
  The namespace is now spelled as C# can declare it: a character an identifier cannot hold becomes `_`, and `_` goes in front of a segment that starts with a digit.
- A typed map no longer reads each child's result with a database call of its own.
  `MapAsync` over calls of a job with a result read the results one child at a time, a thousand reads for a thousand children; it now reads them 128 to a call.
  A child the read does not answer is still read alone: one whose result is over 32 KiB, so that one call carries a bounded number of bytes, or one that stored no result.
  Each child's outcome is what it was.
  The one difference is which error comes first: within a group of 128, a result that cannot be read as the map's type is refused when the group's read returns, which can be before an earlier child's own read would have failed.
- The tutorial and the guides say what `FailureCount` is.
  They said it counts the attempts in a row that failed; a sleep, a wait or a completed step between two failures does not reset it, so a long workflow spends one retry budget from start to finish.
  What sets it back to 0 is a success, a restart, and a permanent job's next firing, and the answers for a long workflow are a child job per stage or a higher `MaxAttempts` ([execution semantics](./developer-guide.md#execution-semantics)).
- The message of a swallowed control exception names both of its causes.
  It ended with a catch clause to write, and a handler that raced a wait with `Task.WhenAny` has no catch.

### Evidence

The engine was certified with one Acta Verify release run on PostgreSQL, SQL Server, and SQLite, on `232a7cd53`, reported in [`docs/reference/benchmark.md`](./reference/benchmark.md) and on [useacta.net/benchmark](https://useacta.net/benchmark).
The commit after it holds this evidence, that report and the figures and version on the site, and changes nothing the engine or Acta Verify runs.

- **Result.** PASS in 4 h 47 min: every correctness, fault, and chaos scenario on every database, and every trial's ledger.
  Of the suite's 396 cases, 377 passed, and the other 19 do not apply to their database, each for a written reason.
  The verdict rests on correctness alone; the speeds below are measurements of this machine.
- **Chaos certification.** On the shipped lease timings, 1,000,000 jobs on PostgreSQL and on SQL Server with a worker killed every 5 s: 84 busy kills reclaimed on PostgreSQL and 80 on SQL Server.
  SQLite passed at 10,000 jobs, with 40 busy kills reclaimed.
- **Throughput.** Four PostgreSQL workers polling completed 34,600 fully executed, durably completed jobs per second for 120 s, with p99 1.8 s.
  Their ladder held 38,100/s offered for 60 s, the rate 1.0.0's run held for 120 s as well; this run's 120 s at that rate completed 38,330 a second with p99 4.2 s, over the 2.0 s target, so the figure is the step below.
  One worker, woken in process, completed 25,400 a second with p99 1.1 s.
  SQL Server completed 18,200 a second on four workers (p99 714 ms) and 18,700 on one (p99 1.6 s); SQLite completed 562 on one worker with p99 122 ms.
  Eight workers over four namespaces completed 38,100 a second on PostgreSQL and 14,994 on SQL Server.
  PostgreSQL's figures on four workers and on one, and SQL Server's over four namespaces, are the highest rate held for 120 s, below a rate that held for 60 s and missed at 120; each other figure held for 120 s at the highest rate that had held for 60 s.
- **Drain.** Eight workers over two namespaces drained a backlog of 1,000,000 jobs at 119,072 a second on PostgreSQL and 77,629 on SQL Server (the steady rate on the database clock); one SQLite worker drained 100,000 at 7,003.
  Over four namespaces the eight drained at 128,318 on PostgreSQL and 111,410 on SQL Server.
- **Compared with 1.0.0.** `acta-verify compare` set this run beside 1.0.0's, the last release with a run of its own, from the same machine and on the same measurement version, and read "regression".
  All 248 scenario runs the two share passed both times.
  No reading was run again: each one below was measured once and is accepted as read.
  PostgreSQL's payloads of 64 KB read p99 1.1 s against 107 ms at 1,000 jobs a second, with the median at 23 ms against 22.
  The drive took 15 ms a write during that trial against 2.6 ms, and in 1.0.0's run the same fell on the payloads of 4 KB and the mixed ones, which now read 35 ms against 199 and 60 ms against 502.
  PostgreSQL on four workers completed 34,600 a second against 38,100, as said above; its one worker's p99 at 28,000 a second read 1.8 s against 1.6 s, and over four namespaces its p99 at 38,100 a second read 1.9 s against 1.4 s, on a ladder that reached 38,100 offered against 42,000.
  Two PostgreSQL drains read lower, four workers on one namespace by 16% and eight over four namespaces by 17%, beside three that read 20 to 40% higher.
  SQL Server's one worker read p99 1.7 s against 906 ms at 18,700 a second, and its four workers 1.1 s against 1.0 s at 15,000.
  Ten children and a join read p99 271 ms against 238 on SQL Server and 434 ms against 385 on SQLite.
  A further group of p99s read 3 to 17 ms higher: on SQLite, fixed CPU work, payloads of 256 B and of 4 KB, and parked work and future high-priority work alongside; on PostgreSQL, a thousand lanes and parked work alongside; on SQL Server, payloads of 256 B and the hot concurrency key.
  Faster: SQL Server on four workers, 18,200 a second against 14,999; SQLite's hundred persisted steps, p99 79 ms against 235, and its ten, 30 ms against 48; and SQL Server's one executor, p99 36 ms against 87.
- **Gates.** The Release build, the formatter, the generated-file check with `--release`, the fast suite and Verify's own tests passed on the tag commit's tree.
  The rest passed on `bf2e6d49d`, the last commit that changes what ships: the three conformance suites, the EF Core suite, the how-tos' tests, every runnable how-to, the Native AOT publish, the package smoke test, and the dashboard's unit, build, size and browser smoke checks.
  Of the four commits between it and `232a7cd53`, one changes documentation, one adds the models below, and two change tests alone; the five specs those two touch passed again on SQLite, SQL Server, PostgreSQL and CockroachDB.
- **CockroachDB and YugabyteDB.** The PostgreSQL conformance suite passed on one-node CockroachDB, 2,182 tests with 36 skipped, and on one-node YugabyteDB, 2,195 with 23 skipped.
  YugabyteDB's first two runs failed one test each, on the test's own premise both times, and the two commits that change tests correct them.
  An enqueue of a child may pass its parent's cancel on YugabyteDB as on CockroachDB, since it serves a row's waiters oldest transaction first as a rule and not as a promise, and the child then ends cancelled by the cancel's walk; the spec now accepts that there.
  A row inserted later can get a lower id on YugabyteDB, which hands each connection a hundred sequence values at a time, and the lane repair fact took the lane it enqueued last for the one with the highest id; it and three older facts no longer read anything from which id is higher.
  The suite then passed whole on a fresh server.
  On three nodes of each, a member was stopped while its jobs ran, twice, and the surviving nodes finished the work; failure and success stamps written through different nodes kept their order in all 60 pairs.
- **Two versions on one database.** The API and worker demo, built on the 1.0.1 packages, installed an empty PostgreSQL database and ran ten jobs, and a worker of the same demo built on packages packed from this release's source then started beside the 1.0.1 worker.
  Sixty jobs enqueued through the 1.0.1 API all succeeded, on both workers.
  Four slow jobs were running on the 1.0.1 worker when it was killed, and the other worker's recovery reclaimed and finished them; four were running on this release's worker when it was killed, and a 1.0.1 worker finished those.
  Each of the eight sent its email once.
  The demo's job runs no step, so this shows two builds sharing a database and each recovering the other's work, and nothing about a step across the upgrade.
- **Models.** The lease, the wait and the step are modelled in TLA+ under `tests/TlaModels`, and every configuration reported what its expected result says: the engine's rules hold in the models of the engine as it is, and each staged defect is found.
  One of them found the defect behind the fix above, an ordinary step whose record landed and whose answer was lost.
- **useacta.net.** The homepage states 34,600 fully executed, durably completed jobs per second on four PostgreSQL workers.
  The benchmark report is a page of the site.
- **Not done for this release.** The dashboard's manual accessibility pass (keyboard, a screen reader, zoom).
  The conformance suites on the other PostgreSQL and SQL Server versions, and the suites on the .NET 11 runtime, run in GitHub's checks alone.
- **Release record.** The run's bundle is `20261223T155732953Z-a126a1dd0d3141f4b1803b5d2515ed7f`, and the `result.json` line of its `checksums.sha256` is `473ca58c6d183f78cc09392213881accf83be15ff0e01a3cd77140ce38be51dc`.
  The three-node run is `20261223T153538478Z-d14890e1b63846fcb11383437d2661fe`, and its line is `4c17e9f94fdbaf1f619e075ce478953149949459f265f7db3bd6581c04a4ed86`.
  Servers: PostgreSQL 18.6, SQL Server 2022 CU27 (16.0.4295.3), SQLite 3.54.0, CockroachDB 26.4.1, YugabyteDB 2026.1.3.1.
  GitHub's checks had not run on this release's commits when these notes were written: they run on the tag, and the packages are published only once every check the publish job waits for is green.

## 1.0.1

Tagged 2026-12-22.
1.0.1 changes how a step's idempotency key is made, and fixes that derivation for good.
A schedule that names no misfire strategy now catches up once, where it skipped.
The release changes no table, routine, view or persisted code and ships no migration, so a database that 1.0.0 provisioned runs 1.0.1 as it is.

### What a consumer must change

**Let steps that send their key finish before the upgrade**: every step's idempotency key changes with this release, once.
1.0.0 made a key from the job's UUID, the step's name, the count of the job's state resets and, for a step with a stored start, the execution that started it.
1.0.1 makes it from the job's UUID and the step's name alone ([the key's derivation](./developer-guide.md#the-keys-derivation)), and from here it does not change again.
A step that 1.0.0 tried and 1.0.1 runs again therefore sends two keys, and whatever holds the effect under its key can take it twice: a provider, or a table of your own with the key in a unique column.
That is a retry in flight during the upgrade, and also a failed or cancelled job restarted, a paused job resumed, a waiting job woken, or the next firing of a permanent job whose last firing failed inside such a step.
Before the upgrade, let work that is between two tries of such a step finish, and look through the failed, cancelled and paused jobs and the permanent jobs for one.
For this one upgrade, do not run 1.0.0 and 1.0.1 workers side by side in a namespace that holds such work, and treat a rollback to 1.0.0 the same way.

**Find an effect of 1.0.0 by the key 1.0.0 sent**: a step's key is computed when it is read and is never stored.
For a step that ran under 1.0.0, `IJobs.ListStepsAsync`, the steps route and the dashboard now show the key 1.0.1 makes, not the one the provider received, and letting work finish first does not change that.
The key 1.0.0 sent is the same derivation over the text `{job}/{name}/{reset count}/{started execution}`, then `/{discriminator}` for `IdempotencyKeyFor`, with both numbers in decimal.
The reset count is the `version` of the job's `sys.reset` row in `checkpoints`, 0 when it has none, and the started execution is the step's `started_execution_number`, 0 when that is null.
Both are the values as they stood when the body ran.
A reset since then has raised the count and removed the step's row, and a restart removes the row of a failed at-most-once step and leaves the count, so for such a step the database no longer holds both.
After a reset, try the counts below the present one; for a row that is gone, try 0 for the execution of a step that stored no start, and the job's execution numbers up to the present one for a step that stored one.

**Name a step that acts at every firing by its firing**: a state reset no longer gives the steps after it new keys.
A `Permanent` job that calls `ResetStateAsync` and charges in a step of one name sent a new key at every firing; it now sends the same key at every firing, and a provider that still holds the key answers with the first firing's result.
Put the firing or the period into the step's name, `$"charge.f{ctx.FiringId:N}"` or `$"charge-{period}"`, or move the work to a `PerOccurrence` job, where every firing is a new job with step keys of its own; that takes a new job name, because a deployed job keeps its delivery ([delivery and capacity](./scheduling.md#delivery-and-capacity)).
Rename the step while no firing of the job is under way: a firing that recorded the step under its old name runs the renamed one again, and the deploy reports the old name as removed ([renaming a step](./developer-guide.md#renaming-a-step-variable-signal-or-timer)).
A discriminator does not replace the name: `step.IdempotencyKeyFor(...)` separates the effects of one body and does not make a recorded step run again.

**Give an effect that must be tried anew a step or a job of its own**: a restarted at-most-once step now sends the key its failed try sent.
1.0.0 gave it a new key, because the restart removes the step's row.
A provider that keeps a failure under its key, as Stripe keeps a decline, now answers the restarted step with that failure.
An effect that is meant to be attempted again, a charge after the card was replaced for one, takes a new step name or a new job ([the step's idempotency key](./developer-guide.md#the-steps-idempotency-key)).

**Name `MisfireStrategy.Skip` on a schedule that must not run late**: a schedule that names no strategy now catches up once.
After downtime, a resume, the end of a timed pause, or a wait for capacity, such a schedule fires once for the occurrences it missed, with the earliest as the firing's occurrence and the latest as its `CoveredThroughUtc`.
1.0.0 skipped them, except the latest when it was less than a minute late, so a restart across a nightly run lost that night's run.
`CatchUpOnce` is now the default of `[Schedule]`, `ScheduleOptions`, a dynamic schedule's options, `jobs schedule upsert` and the HTTP upsert.
A declared schedule that names no strategy moves to `catch-up-once` at the first deploy of a build compiled on 1.0.1; a dynamic schedule keeps the strategy it was stored with until it is upserted again without one.
Two things follow: a resumed schedule fires at once when an occurrence passed while it was paused, and a job that runs more than a minute past its next occurrence runs again as soon as it settles, so one that always overruns its interval runs back to back.
Where a late run is worse than none, a morning mail for one, name `Skip`, which runs an occurrence only while it is less than a minute late, or bound how late a run may be with `ExpireAfter` and `ExpireAction` ([catch-up, misfire, and expiration](./scheduling.md#catch-up-misfire-and-expiration)).

### Additions

- `ACTA0160` warns at build when the handler of a `Permanent` job calls `ResetStateAsync` and a step of one fixed name there reads its idempotency key, plain or with a constant discriminator: every firing would send the first firing's key ([ACTA0160](./diagnostics.md#acta0160)).
- `ACTA0161` warns at build when a name a handler records, or the discriminator of `step.IdempotencyKeyFor`, is written with a value that can change between executions: `Guid.NewGuid()`, the clock, a random number, `ctx.ExecutionNumber` or `ctx.WorkerId`.
  A later execution then looks under another name, or sends another key.
  Only a value written into the argument itself is reported: a local is not followed, and a value a step or `GetOrSetVariableAsync` recorded is sound until `ResetStateAsync` clears it ([ACTA0161](./diagnostics.md#acta0161)).
- The how-to [testing a crash after a reset](../learn/800-testing/807-testing-a-crash-after-a-reset/) loses an attempt after `ResetStateAsync` committed, runs the firing again, and counts what a fake payment provider received: two requests under one key, and one charge.
  On 1.0.0 the same test fails, with two keys.
  The developer guide's [testing a lost attempt](./developer-guide.md#testing-a-lost-attempt) shows the moves.
- The dashboard's job page offers **Cancel remaining descendants** on a Cancelled job that may still have a descendant running.
  A cancel reaches a job's descendants one at a time, and only a second cancel finishes one that was cut short; the page offered no cancel on a finished job, so that second cancel needed the CLI or the API.
  The action sends the version the page read, so a job restarted in the meantime is left alone, and the page says that it changed.
- The dashboard's message after an input update adds that steps already recorded keep their results.
  It said only that the job runs with the new input on its next attempt, and a restart keeps every step that succeeded, so such a step returns what it computed from the old input.
- `llms.txt` has **Watch a job**, and with it `jobs explain`, right after the first run, inside the part of a long page that a fetch tool keeps.
  It also says what the generated manifest's namespace is: the project's `RootNamespace`, which is the project's name unless a project file sets it.
- The operator guide says which storage parameters Acta sets on its PostgreSQL tables and what holds vacuum back beside an open transaction, and has two queries that show whether vacuum keeps up and what holds it ([PostgreSQL vacuum health](./operator-guide.md#postgresql-vacuum-health)).
  It no longer says that an open transaction does not slow a claim: a claim from its watermark starts past the dead entries, and the claim a worker makes from the head of the index walks them until vacuum can remove them.

### Fixes

- A step's idempotency key no longer moves with the job's history.
  A deploy that added `atMostOnce: true` or `recordStart: true` to a step gave a job that had already tried the step a new key for its next try, so a provider that took the first try's effect took a second one.
  A restart of a failed at-most-once step did the same, because the restart removes the step's row.
- An attempt lost after its `ResetStateAsync` no longer repeats its effects under new keys.
  Such an attempt runs again from the top, finds no step recorded, and runs its steps again; each now sends the key it first sent, where 1.0.0 sent a new one and the provider acted twice, also when the steps were named by the firing.
- A late record is still refused after a reset.
  The count of a job's state resets stays in the database as what it also was, the fence of a step's record: `record_job_step` stores a record only while the count is the one its body began under, which two facts of `RecordJobStepSpec` hold on every provider.
- A deploy no longer uses up ids for what is already deployed.
  On every database but SQL Server, each deploy drew a 32-bit schedule id for every schedule its build declares that was already there, and a deploy that added or changed one job drew a definition id for every job its build declares.
  A deploy now draws a definition or schedule id only for a row it adds, and no job id for a permanent job that is already there.
- A cancel that answers a version conflict no longer cancels the job's descendants.
  Given an `expectedVersion` that a Cancelled job had moved past, the call answered the conflict and still cancelled every descendant that had not finished.
  The fix is in the host that runs the cancel: a dashboard that reaches another application's ledger through that application's API has it once that application runs 1.0.1.
- The dashboard's message for a refused restart names the causes it left out or misnamed: a job past its `Strict` deadline, a schedule that was removed, and a retired definition where it said a retired schedule.
- The test host no longer advises advancing a clock it does not expose.
  `ForceScheduleDueAsync` on a schedule bound to a calendar, and the developer guide beside it, now point to `TriggerAsync` alone.

### Evidence

1.0.1 has no Acta Verify release run on PostgreSQL, SQL Server and SQLite of its own, and 1.0.0's stands for it.
The release ships no migration and changes no table, routine or view, and the statements it changes are a deploy's and the step list's, with a comment in the state reset's, so the SQL that claims, completes and recovers a job is the SQL that run certified and measured.
What did change is held by the gates below, each run on `4413173e8`.
Not measured on 1.0.1's binaries, then: the chaos certification and every throughput figure, which stay 1.0.0's.

- **Gates.** Each passed on `4413173e8`: the Release build, the formatter, the generated-file check with `--release`, the fast suite, the three conformance suites, the EF Core suite, Verify's own tests, the how-tos' tests, every runnable how-to, the Native AOT publish, the package smoke test, and the dashboard's unit, build, size and browser smoke checks.
- **CockroachDB and YugabyteDB.** The PostgreSQL conformance suite passed on one-node CockroachDB, 2,171 tests with 36 skipped, and on one-node YugabyteDB, 2,184 with 23 skipped.
  YugabyteDB's first run failed one test on the server's limit, not on Acta: its test database still held the schemas of earlier runs, and the server refused one more table past its ceiling of tablets.
  The suite passed whole on a fresh server.
  On three nodes of each, a member was stopped while its jobs ran, twice, and the surviving nodes finished the work; failure and success stamps written through different nodes kept their order in all 60 pairs.
- **Two versions on one database.** The API and worker demo, built on the 1.0.0 packages from nuget.org, installed an empty PostgreSQL database and ran ten jobs.
  `jobs migrate` of the same demo, built on `4413173e8` with `AddCli()` added to its worker, then found the schema up to date and deployed the namespace, and a worker of that build started beside the 1.0.0 worker.
  Sixty jobs enqueued through the 1.0.0 API all succeeded, 32 on the 1.0.0 worker and 28 on the other.
  The demo's job runs no step, so this shows two builds sharing a database and nothing about a step's key across the upgrade, which changes as the first item of this release says.
- **Not done for this release.** An Acta Verify release run on PostgreSQL, SQL Server and SQLite, as said above.
  The dashboard's manual accessibility pass (keyboard, a screen reader, zoom).
  The conformance suites on the other PostgreSQL and SQL Server versions, and the suites on the .NET 11 runtime, run in GitHub's checks alone.
- **Release record.** The three-node run's bundle is `20261222T180951117Z-48fe9ab376cc4b14a11e2768e4ce532c`, and the `result.json` line of its `checksums.sha256` is `2750c0c6dbae551177910c17dce7bcd468382258e1932b4c8bf9de35b090b476`.
  Servers: PostgreSQL 18.6, SQL Server 2022 CU27 (16.0.4295.3), SQLite 3.54.0, CockroachDB 26.4.1, YugabyteDB 2026.1.3.1.
  Two commits follow `4413173e8`, and both hold documentation alone: the guidance on PostgreSQL's vacuum, and this evidence with the version on the site.
  GitHub's checks had not run on this release's commits when these notes were written: they run on the tag, and the packages are published only once every check the publish job waits for is green.

## 1.0.0

Tagged 2026-12-21.
1.0.0 is the first release that is not a candidate, and its packages install without `--prerelease`.
It freezes the data model: the schema, the persisted codes, the stored names, and the stored serialized contracts.
From here a schema change ships as an additive migration and the baseline is never re-cut, so every later upgrade is a migration on the database you have ([freeze policy](./compatibility-and-support.md#freeze-policy)).
The baseline was re-cut one last time on the way, so storage a release candidate provisioned is drained and provisioned again, by the steps below.

### What a consumer must change

**Give each pass of a loop its own step name**: a step name names one step of the job.
A `RunStepAsync` called for a name whose body is still running, as `Task.WhenAll` over `ctx.RunStepAsync("send", ...)` does, now throws `StepFailedException` before the second body, and the job fails at once; before, both bodies ran, the second record was refused, and a retry replayed the first result into every call.
`ACTA0158` warns at build when a step in a loop, or in a lambda handed to LINQ, `Parallel` or `ForEach`, has a name with nothing of the pass in it, which also catches the `foreach` form, where only the first pass's body ever ran.
Name the step for its item: `$"send-{line.Id}"`.

**Raise a signal before its wait's deadline**: the deadline is now the cutoff.
A raise at or after it answers `Rejected` with `Reason` `wait-expired`, also while the job has not woken yet; before, such a raise won until the job re-entered, so an approval could land after its deadline whenever the job was slow to wake.
A signal raised before the deadline is delivered however late the job reads it, and a child that lands between the deadline and its parent's re-entry still counts.

**Lower a backoff multiplier above 1000**: a multiplier is now at most 1000, where the backoff expression took up to 99999.9999.
A `[Job]` with a larger one is a build error (ACTA0105) and an override with one is refused.
Nothing useful is lost: past the ratio of the cap to the first delay every multiplier gives the same curve, and at 1000 a curve is its first delay, one step, and then its cap.
`Backoff.Exponential` holds the same bound.
It took any multiplier from 1.0 up, so it could build a backoff whose own text `Backoff.Parse` refused.

**Set a fence column back to 0 if rc.17 filled it**: `held.FencingToken` is now a count, where rc.17 handed out the database time in microseconds.
A row that kept an rc.17 token holds a far larger number than any count and would refuse every new holder, so clear it once, after the last rc.17 worker has stopped: `UPDATE products SET fence = 0`.
The count never depends on a clock: a later holder of a lock always gets a larger number, also after a clock is set back, between two nodes of a cluster, and within one millisecond on SQLite.
The property, the sample in the guide and the `WHERE fence <= @fence` check are unchanged.

**Delete `PrefetchSlots` from your options**: `JobsOptions.Advanced.PrefetchSlots` is gone, and code that sets it no longer compiles.
A key left in a settings file is ignored.
It let a worker claim jobs ahead of its free executors, so a crash could charge a job an attempt that never ran; it was off by default, and a worker that never set it behaves as before.
To give a worker more work at once, raise `MaxConcurrentExecutors`.

**Reprovision Acta's storage in any release-candidate database**: the routines `raise_job_signal`, `enqueue_job`, `enqueue_jobs`, `claim_jobs`, `reclaim_stuck_jobs` and `complete_executions` changed, `locks` gained the sequence `locks_fence_seq`, the table `sequences` is new, `events` has another key on SQL Server, `jobs.correlation_key` is longer, the index `ix_jobs_state_lane_member` is the unique `ux_jobs_state_lane_position`, the index `ix_schedules_tenant` leads with `tenant_id`, tables gained checks, `jobs_state`, `alerts`, `schedules` and `schedules_state` gained foreign keys, SQL Server's column defaults gained names, and all of it ships in the baseline, so the baseline is re-cut.
A database stamped by a release candidate is refused at startup, and nothing translates its rows: its jobs, schedules and history do not carry over.
Only what this Acta installation created is dropped: never the database, never a SQLite file that holds anything else, never a table of your application, and never whatever happens to match a name prefix.
The work is drained while the release candidate still runs, so the order matters:

1. Write down what the installation owns, and back up the ledger's database and each producer's database.
   On PostgreSQL and SQL Server the ledger is the schema `Schema` names, `acta` unless you set another.
   On SQLite it is the tables and views [`schema-sqlite.sql`](./reference/schema-sqlite.sql) creates, with your `Schema` in place of `acta`.
   A candidate before rc.15 named them without the prefix; its own `schema-sqlite.sql`, at its tag, lists them.
   A producer's outbox table is not part of the ledger: it is `acta_outbox` in the producer's default schema unless `Table` and `Schema` say otherwise.
   Where the producer's database is the ledger's own, the outbox stays out of the drop: on SQLite its default name starts with the default prefix.
   Note everything in that schema, or under that prefix, that Acta did not create.
   Note also what was made while the candidate ran, since a deploy brings back only what your code declares: tenants, published calendars, dynamic schedules, definition overrides and retirements, suspensions and pauses, and the namespace details an operator set.
2. Stop new work at its source, and keep the release candidate's workers and relays running.
   Close the requests that enqueue, stop the producers that stage outbox rows, and pause your own schedules.
   Leave the `sys.` schedules running and suspend no namespace: `sys.outbox` is the relay.
   Where a process also runs workers, keep it running and close only its inbound traffic.
   A job runs only while a worker of its namespace runs, and an outbox row moves only while a worker with that source's relay runs, so let the jobs that matter finish and every outbox drain.
   Requeue or discard the rows an outbox quarantined, having kept the payloads you still need ([Quarantined outbox rows](./operator-guide.md#quarantined-outbox-rows)).
   Write down each job that will not finish, the waiting and the delayed ones too, with the key your business knows it by, so you can enqueue it again.
   Where an attempt may have stopped mid-effect, find out what the effect did before you plan to run it again.
3. Once no job is executing ([In-flight jobs and owners](./operator-guide.md#in-flight-jobs-and-owners)) and no outbox row is pending or claimed, stop the remaining release-candidate processes and keep them from starting again.
   The check comes before the stop: only a running worker takes back an attempt whose worker died.
   Then take the backup you would restore from.
   A release candidate and 1.0.0 never write to the same ledger.
4. Drop what step 1 found to be Acta's, and nothing else.
   On SQLite drop the tables and views of step 1 by name; a file that holds nothing but the ledger can be set aside for a new one.
   On PostgreSQL and SQL Server a ledger schema that holds nothing of yours, and that nothing of yours depends on, goes whole.
   On PostgreSQL `DROP SCHEMA ... CASCADE` takes a view or a foreign key of yours that depends on the ledger with it, and SQL Server drops a schema only once its objects are gone.
   So on PostgreSQL run the drop inside a transaction and read its notice before you commit: each `drop cascades to` line names an object the drop takes, up to a hundred of them, with the rest in the server log.
   A line that names something outside the ledger's schema is yours: roll back, and decide what becomes of it before the ledger goes.
   The grants made on a dropped schema go with it, so make them again ([Migration ownership](./operator-guide.md#migration-ownership)): on SQL Server once `jobs migrate` has created the schema, and on PostgreSQL create the schema yourself first where the deploy login may not.
   A schema that holds more, as it does when `Schema` names a schema of your application, stays: drop the objects Acta's script creates there by name ([`schema-pg.sql`](./reference/schema-pg.sql), [`schema-mssql.sql`](./reference/schema-mssql.sql)) and leave the rest.
   The scripts name every table, view, routine, sequence and type rc.17 created; rc.15 and rc.16 also created the routine `complete_job_step`, and an older candidate's own script, at its tag, names what it created.
   On PostgreSQL and SQL Server drop each drained outbox table a release candidate created, and create it again with `{Provider}Migrations.ApplyOutboxAsync` or the script `CreateOutboxScript` returns: `correlation_key` is longer, and on SQL Server a table from rc.16 or earlier also differs in its key and time columns.
   On SQLite an outbox table from rc.15 or later stays as it is, and one from an earlier candidate is created again.
5. Provision, and bring the work back.
   Set every `fence` column back to 0, as the entry above says: a ledger provisioned again counts from 1.
   Run `jobs migrate` and read the jobs it deployed.
   Where a schedule your code declares names a calendar, the deploy fails until that calendar is published: apply the schema alone with `{Provider}Migrations.ApplyAsync` or the provider's script, publish the calendars, then run `jobs deploy`.
   Register the tenants before anything names them, then make again the rest of what step 1 noted.
   Start the 1.0.0 workers and relays, then let new work in, a little at a time.
   Enqueue what step 2 wrote down, and follow one job, one schedule and one relayed outbox row to their end.

**Read `llms.txt` from the site or from a package**: the repository holds one copy, `site/llms.txt`, served at useacta.net/llms.txt and packed into every package as before.
The copy at the repository root is gone, so a link to it there no longer resolves.
Its long bullets are now a sentence and sub-points each, with no word changed, so an assistant finds one fact on one line.

### Additions

- A correlation key holds up to 128 UTF-16 units, as every other key does.
  It held 64, which a key composed of two ids did not fit.
  The lengths of the key and name columns are final at 1.0: the freeze policy no longer lists a longer text column among the changes a 1.x release may make, because PostgreSQL does not alter a column a view selects and the views are the published contract.
- The schema refuses two rows that no engine path writes and that hand-written SQL could: a code outside 0 to 255 on PostgreSQL and SQLite, as SQL Server's `tinyint` always did, and a job's event without its `lineage_root_job_id`.
  A read fails on the first and the lineage reads miss the second, so each now fails at its write.
  A code column still takes any id in the range, so a newer build's code is stored as before.
- A type of the project that has a generated manifest's name is a build error that says so (ACTA0159).
  The manifest of `[assembly: JobNamespace("shipping")]` is the class `ShippingJobs` in the project's root namespace, so a handler class named `ShippingJobs` there was a second definition, which the compiler reported as `CS0101` in the generated file with no word of the cause.
  The error is now reported at the project's own type and says to rename it.
  `ACTA0154`, for a project with jobs and no namespace, also says that the name names the generated class.
- The HTTP API's 400 for a query parameter a route does not declare lists the ones it takes: `Unknown query parameter 'job'. This route takes: createdFromUtc, createdToUtc, cursor, ...`, or says the route takes none.
  It named only the unknown parameter, and the caller had to open the OpenAPI document to find that the events filter is `jobRef`.
- A host that does not call `AddCli()` and is started with a `jobs` verb logs a warning that names the verb: `Acta: started with 'jobs explain', but the app does not call AddCli() in AddActa: the arguments are ignored and the workers start.` Such a host started its workers without a word, so `dotnet run -- jobs explain ...` looked like a hang.
  The warning names the verb alone, never its arguments.
- `IJobs.GetSignalValueOrDefaultAsync<T>(jobRef, name)` and `IJobs.TryGetSignalValueAsync<T>(jobRef, name)` read the value a signal of a job was raised with, as its type, from outside the job: `var decision = await jobs.GetSignalValueOrDefaultAsync<Decision>(jobRef, "approved", ct);`.
  They decode with the serializer the app registered, as the variable and step-result reads do.
  A page that showed a received decision had to read the stored payload with `GetCheckpointValueAsync` and deserialize it by hand.
- The events list reads a job's events and its direct children's as one timeline: `new ListEventsQuery(Job: jobRef, IncludeChildren: true)`, and `includeChildren=true` on `GET /jobs/{jobRef}/events` and on `GET /events` beside `jobRef`.
  A screen that shows a parent with its children read each child's timeline in a request of its own and merged them.
  It is one level, paged and totalled as a job's own timeline is, and it adds no index: every page reads all the events of the job and its children before it takes the newest, so its cost grows with their number.
  One job's own timeline is planned as before.
- A database step stores a write to the application's own tables together with the step's record: `await ctx.RunDbStepAsync("deduct-balance", async step => { await step.Connection.ExecuteAsync(sql, args, step.Transaction); });`.
  The first read of `step.Transaction` or `step.Connection` opens a connection to the ledger's database and begins a transaction, and when the body returns Acta writes the step's record on it and commits.
  A crash leaves the write and the record, or neither, where an ordinary step's own database write needed a unique key or a table of applied keys to be safe to repeat.
  A job enqueued on `step.Transaction` exists only if the step commits.
  With `Acta.EntityFrameworkCore`, `step.Db<ShopDb>()` hands the body a context on that transaction, and the body's `SaveChangesAsync` writes its entities and its staged jobs there.
  No `ctx` call works inside the body, and a commit that fails ends the attempt with `OutcomeUnknownException` so the next one reads the record ([database steps](./developer-guide.md#database-steps)).
  It changes no table and no routine.
- A step can store its start, so a screen shows it while it runs: `await ctx.RunStepAsync("charge-card", () => gateway.ChargeAsync(order), recordStart: true)`.
  An ordinary step is stored once, when it succeeds, so `ListStepsAsync` showed it only then, and a progress screen kept a variable beside each step.
  A step with `recordStart: true` lists as `pending` from the moment its body begins and `succeeded` once it is recorded, and the dashboard draws it as started under its execution.
  It costs one more database write per step.
  A failed or lost attempt leaves it `pending`, and the retry runs the body again under the same key.
  Its key is made from the execution that started it, as an at-most-once step's is, so a deploy that adds the switch gives a job that had already tried the step a new key for its next try.
- Several workers on one namespace finish a backlog of plain jobs sooner on PostgreSQL and SQL Server.
  On PostgreSQL their claims take turns, where each read past the rows the others had just locked.
  On SQL Server a batch of finished jobs writes its events in one turn, where the sessions queued for the same page once per event ([event append lock](./sql-internals.md#event-append-lock)).
  There `events` is now keyed `(namespace_id, created_at_utc, event_id)`, as on PostgreSQL, and is stored without row compression.
  A hand-written SQL Server query that filters `events` by `worker_id` needs its `namespace_id` as well to seek.
- A worker that falls behind on writing its completions finishes a backlog sooner on PostgreSQL and SQL Server.
  A worker wrote what its handlers finished in one database call at a time, so the server worked through a worker's completions on one session.
  When a worker takes a full batch to write and another full batch already waits, it now writes the waiting one on a second call, and it is back to one call when less than a full batch waits ([a second completion call](./sql-internals.md#a-second-completion-call)).
  The second call takes one more connection from the pool while it runs.

### Fixes

- The tables refuse two values the engine cannot run.
  A job priority that is not one of the five bands was stored by a hand-written statement and then never claimed, because the claim seeks the bands by name; `jobs_state` and `definitions` now hold a priority to 10, 50, 70, 90 and 100.
  An attempt limit above 32767 could never be reached, because a job's failure count stops there; `definitions` now holds the limit and its override to 1 through 32767.
  Acta's own entries already refused both.
- A running job no longer loses its lease while its row is held without a gap.
  A lease renewal skips a row another transaction holds, every handler write holds its job's row, and every child that lands holds its parent's.
  A handler that enqueued children in a loop while they finished on other workers was skipped at every renewal, stopped at its lease deadline with nothing failed, charged an attempt, and could end Failed after `MaxAttempts`.
  The heartbeat now renews a row every skipping ask found held with one renewal that waits for it, for at most a quarter of a beat.
  PostgreSQL and SQL Server; SQLite has one writer and never skipped.
- A schedule pause stores its end cut to the millisecond, the finest instant every provider keeps.
  On SQL Server a repeated pause whose end fell between two milliseconds was applied again and wrote a second `schedule.paused` event where it should answer `AlreadyInState`.
- A job's deadline is judged by the database's clock: the instant the claim read plus the time run since.
  `ctx.IsOverdue`, `ctx.TimeUntilDeadline`, the Strict cancel at admission and the Strict check on a retry read the host's clock before, which is compared with the database's only at startup, so a host whose clock moved ahead later cancelled Strict jobs that still had time.
- A handler that kills its worker after a wait timed out now spends its retry budget.
  Recovery does not charge the attempt that woke on a wait's deadline, marked the wait expired and then lost its worker, because the timeout was already decided.
  It read that from the expired wait alone, so every later attempt that died in the code after the wait was free too, and such a job never reached `MaxAttempts`.
  Only the attempt that expired the wait is free now.
  A change to `reclaim_stuck_jobs`, part of the baseline re-cut.
- The recovery pass's lane repair no longer visits the same first 1,000 lanes of a namespace on nearly every pass.
  The pass drew its random start from the lane ids of every namespace, so in a namespace that held a small part of them the start fell outside nearly every time and the walk began at its first lane again.
  The start is now drawn between the namespace's own lowest and highest lane id.
  It mattered only to a namespace with more than 1,000 lanes, and only for a lane stranded by a hand edit.
  A change to `reclaim_stuck_jobs`, part of the baseline re-cut.
- PostgreSQL: a restart of a child no longer races the raise of the first latch on it.
  An operator's cancel of a child raises the child's outcome on its parent after the cancel commits.
  A parent that had not waited on the child yet has no latch row, so a restart of the child in that instant had nothing to wait for, and the raise then stored `Cancelled` for a child that was running again.
  The raise now holds the child's row, which a restart takes first.
  SQL Server queued the two on the latch's lock already.
  A change to `raise_job_signal`.
- The alert projector stops a pass at its 30-second budget alone.
  A pass also stopped after 10,240 events, about a third of that time on a fast database, and waited for the next minute: a namespace whose jobs sleep, wait, call children or retry at more than about 170 a second fell further and further behind, its alerts later and its retention held with them.
  A pass still runs once a minute and still sends one bounded batch, so a burst of failing jobs gets no more than half of one connection.
- The HTTP API answers a malformed request as the caller's error where it answered a server fault or an outage.
  A page cursor whose text is half a surrogate pair answered 500 and is now 400.
  A JSON body in a charset the server has no encoding for answered 500 and is now 415.
  A value the database will not store, as PostgreSQL will not store a NUL character in text, answered a retryable 503 and is now 400.
  A date-time query parameter takes the eight or nine fraction digits a nanosecond clock writes, as Go's and Java's do, where it answered 400; the instant keeps seven.
- Dashboard: a definition override that takes a number takes digits only.
  `86,400` was saved as 86 and `30d` as 30, each reported applied; the save now names the field and sends nothing.
- Dashboard: a schedule pause or resume that changes nothing says so, where it said the schedule was not found, and an orphaned schedule offers no pause, which the server answers not found.
- Dashboard: a paused schedule offers no `Trigger now`, which the server refuses until the schedule resumes; the button returns with the resume.
- A handler's wait on a job that is not its own child fails the job at once, with a message that names the job.
  `ctx.WaitChildAsync` on a job enqueued through `IJobs` parked the handler's job for good, since only a child raises the latch its parent waits on, and under a timeout it waited the whole timeout and answered `TimedOut`.
  A child enqueued, called, mapped or found by name through the context costs no extra read; any other handle is read once at each wait.
- SQL Server: a cancel waits for an open transaction that enqueued a child of the job from outside a handler, and cancels that child with its parent; a child enqueued behind the cancel is refused as `ParentUnavailable`.
  With `READ_COMMITTED_SNAPSHOT` on, a child enqueued alone in such a transaction was stored under its cancelled parent and ran.
  The cancel now locks both of the job's rows and the enqueue reads its parent's status once it holds the parent's `jobs` row, as on PostgreSQL.
- SQL Server: a batch that enqueues children from outside a handler no longer holds their parent's state row.
  While such a transaction stayed open, the parent could not be claimed, run or finished.
  Single and batch enqueues hold only the parent's `jobs` row, which no claim, attempt or completion takes.
- The developer guide and `llms.txt` say what an enqueue under a used idempotency key does with its input: nothing.
  The key names one job, the answer is that job with `Action` `Deduplicated`, and the repeat's input is neither compared nor stored.
  No behavior changed.
- The `ACTA0108` warning says what each recording level keeps: `EventRecording.Failures` keeps failed attempts and control actions, and `EventRecording.Audit` keeps every event.
  It named `Failures` alone, and a job whose screen shows its whole timeline needs `Audit`.
- `ACTA0158` no longer reports a step after which its loop always ends.
  A handler that loops over waits and, on the answer that ends the loop, runs one step and returns, runs that step once, and the warning for a fixed step name in a loop fired on it all the same.
  The warning now stays silent when every path on from the step returns, throws or breaks out of the loop; a path that reaches the end of the body or a `continue` is still reported.
- PostgreSQL: a completion that waited on a cancel or a reclaim of its job answers what took the job.
  It landed nothing, as before, but its answer read the job as it stood before the other transaction committed: a reclaimed job answered `AlreadyTerminal` where it is `NotOwner`, and a cancelled one answered with the status `Executing`.
  The worker's `completion skipped` log line carried that answer.
  No job ended in a wrong state, and SQL Server and SQLite always answered correctly.
- An operation takes the same steps in the same order on every database, and a test holds its three SQL files to that.
  Where they differed, the same call could answer or store something else on one of them:
  - PostgreSQL: an enqueue in the caller's transaction counted its delay from the moment that transaction opened, so a job due in ten seconds could be due at once; it counts from the enqueue, as elsewhere.
  - PostgreSQL: a reprioritize or a reschedule waited for an application's open transaction that had enqueued a child of the job; it waits for none now.
  - PostgreSQL: a schedule its failure policy paused while it waited for a free slot kept that waiting status; it reads as scheduled, and paused, as elsewhere.
  - SQL Server: a deploy that changed a schedule's description in letter case or trailing spaces alone, or a deployment's owner or description in trailing spaces alone, did not store the change.
  - SQL Server: the overview's oldest ready age and schedule lag counted second boundaries and could read one second high.
  - SQL Server: an enqueue that broke a tenant rule and also used another tenant's idempotency key was refused for the key; it is refused for the rule, as elsewhere.
  - SQLite: a completion that paused its schedule listed `schedule.paused` before the attempt that caused it.
- PostgreSQL: a restart of a finished root of a schedule that waited on a retire of its definition, or on a deploy that dropped its schedule, answers `Rejected`.
  It read the schedule and the definition as they stood before the other transaction committed, so it answered `Applied` and charged the root to a schedule the deploy had just orphaned, where the root ran once more, or to a retired definition, where the worker cancelled it at the claim without running it.
  The restart now takes the schedule's state row in a statement of its own and decides after it.
  SQL Server answered correctly while its plan read the state row first and takes the lock the same way now; SQLite runs one writer and was never affected.
- A graceful stop that arrives as a worker starts its first job waits for that job.
  A worker named the drain a stop waits for only after its first claim had returned, and on SQLite, where a claim finishes without leaving its thread, the first handler could be running by then.
  A stop in that gap found nothing to wait for and cancelled the handler; the row stayed Executing, and recovery ran the job again after its lease.
  The drain is now named before the worker claims.
- `acta.completions.unsettled` counts completion writes alone.
  An attempt whose start repeated a failed read, of its tenant's name or of its schedule's firing, was counted there too, so the instrument rose with no completion waiting.
- The tables refuse two more rows that only hand-written SQL could store.
  An event of a job's attempt without its execution number stopped the namespace's alert projector at that row, and on SQLite a blocked job without the time it is due could not be promoted.
  Each now fails at its write.
- A schedule parked by its tenant's suspension comes back due when it is moved to an active tenant, whatever it was waiting for.
  The move restored only a schedule that waited for its next occurrence.
  One that an operator had just resumed, that waited for capacity or for its job, or that was failing kept no next evaluation: it showed as active and never fired again.
- Retention keeps the event of the timed-out wait that ended a job for as long as the job stays as it ended.
  A restart reads in that event which wait to open again, so a job restarted after `Retention` had passed kept its expired wait and met the same timeout at once.
  The event goes with the rest once the job is restarted or deleted.
- Retention holds a stopped worker's row back with the events the alert projector has not read yet, as it holds jobs and events back.
  The row went at the plain window, before an event that names it.
- SQLite: registering a tenant that is already there takes no tenant id.
  Each repeat took one, so the id of the next new tenant jumped by the number of repeats.
- The source generator loads on every .NET 10 SDK.
  It was built against the compiler of a later SDK band than 10.0.100, so a project built with an older SDK got warning `CS9057` and no generated manifest.
- The cache of parsed cron expressions is emptied at 1,024 entries.
  A process that upserted schedules with ever new cron expressions kept every parsed one for its lifetime.
- Dashboard: a tenant named `new` opens.
  Its address, `#/tenants/new`, was the registration form's; the form is now at `#/register-tenant`.
- Dashboard: a save of a tenant's or a namespace's details after your own suspend or resume no longer overwrites what another administrator saved in between.
  The page took the version the suspend or resume answered, which counts the other administrator's write too, so the save passed the version check; it now takes that version only where it is its own write alone, and the save meets the version conflict.
- The message that refuses a release candidate's database at startup says to let that candidate finish its work, then drop what Acta created and nothing else, and names these notes for the steps; it said to drop the database.
  The message SQLite gives for a file of a candidate before rc.15 says to drop that candidate's tables or use a new file, where it said to delete the file.
- Dashboard: the outbox Discard and Requeue act on the rows their dialog counted.
  The dialog showed the count from the relay's last tick and sent a command for every quarantined row, so the relay could delete or requeue rows that were quarantined after the operator looked.
  The panel now reads the quarantined rows as its dialog opens and names exactly those, a thousand at a time.
  On a host that runs no relay for the namespace it cannot list them: it offers a requeue of every row, which says so, and no discard.
  `POST /outbox/{jobNamespace}/requeue` without `jobRefs` and `/discard` with `"all": true` still take every row quarantined when the relay applies them, and their descriptions now say so.
  They also say what the audit event keeps: the reason, the count of rows and at most ten of their refs, where the documentation promised every ref.
- Dashboard: the Actions menu closes when the action you confirmed leaves it.
  After a suspend or a pause the menu stayed open over the Resume button that had taken the action's place beside the state.
  It now closes, and focus moves to the state.
- SQL Server with `READ_COMMITTED_SNAPSHOT` off: the dashboard's reads and the recovery pass no longer wait on an application's open enqueue.
  The jobs list, the events list, a job's page, `ExplainJob` and the recovery pass's read of stale child latches joined other jobs by key with no seek hint, so on a small `jobs` table the plan scanned and stopped at the uncommitted row until its transaction ended.
  Each join now seeks by its key, and the stale-latch read starts from the pending latches.

### Evidence

The engine was certified with one Acta Verify release run on PostgreSQL, SQL Server, and SQLite, on `a070530c3`, reported in [`docs/reference/benchmark.md`](./reference/benchmark.md) and on [useacta.net/benchmark](https://useacta.net/benchmark).
The two commits after it add documentation, text and one corrected unit test, named in the release record below; they change nothing the engine or Acta Verify runs.
A first run, the same night on `b30311940`, passed as well.
Beside it one case of the conformance suite failed on CockroachDB, on the test's own premise: an enqueue of a child may pass its parent's cancel when CockroachDB queues the waiters again, and the child then ends cancelled by the cancel's walk.
`a070530c3` corrects that test and nothing else, and the gates and the whole run were repeated on it.

- **Result.** PASS in 4 h 52 min: every correctness, fault, and chaos scenario on every database, and every trial's ledger.
  Of the suite's 398 cases, 379 passed, and the other 19 do not apply to their database, each for a written reason.
  The verdict rests on correctness alone; the speeds below are measurements of this machine.
- **Chaos certification.** On the shipped lease timings, 1,000,000 jobs on PostgreSQL and on SQL Server with a worker killed every 5 s: 84 busy kills reclaimed on PostgreSQL and 81 on SQL Server.
  SQLite passed at 10,000 jobs, with 31 busy kills reclaimed.
- **Throughput.** Four PostgreSQL workers polling held 38,100/s offered for 60 s and again for 120 s, completing 38,100 fully executed, durably completed jobs per second with p99 1.7 s.
  One worker, woken in process, completed 24,200 a second with p99 722 ms.
  SQL Server completed 14,999 a second on four workers (p99 941 ms) and 19,600 on one (p99 1.9 s); SQLite completed 536 on one worker with p99 35 ms.
  Eight workers over four namespaces completed 38,100 a second on PostgreSQL and 16,461 on SQL Server.
  PostgreSQL's four-worker figure and SQL Server's one-worker figure held for 120 s at the highest rate that had held for 60 s; each other figure is the highest rate held for 120 s, below a rate that held for 60 s and missed at 120.
- **Drain.** Eight workers over two namespaces drained a backlog of 1,000,000 jobs at 121,920 a second on PostgreSQL and 78,614 on SQL Server (the steady rate on the database clock); one SQLite worker drained 100,000 at 7,008.
  Over four namespaces the eight drained at 145,198 on PostgreSQL and 107,614 on SQL Server.
- **Compared with rc.17.** `acta-verify compare` set this run beside rc.17's, from the same machine and on the same measurement version, and read "regression".
  One reading was run again on both releases, back to back, each alone on a fresh server: SQL Server's hot lane, whose p99 at 100 jobs a second read 312 ms against rc.17's 49 ms.
  It did not survive: rc.17 read 66 and 42 ms, and this release 42 and 44 ms.
  A lane turn on SQL Server is about three durable commits, so its tail follows the log's flush wait, which moved between 0.7 and 2.3 ms a flush on this machine, at times inside one trial.
  The other readings were measured once, are not rerun, and are accepted as read.
  SQL Server on four workers completed 14,999 a second against 17,195: its ladder held 16,500 offered for 60 s where rc.17's held 19,100, and missed the 120 s window at 16,500 on p99, 2.1 s against the 2.0 s target, while eight workers over four namespaces held that rate for 120 s.
  PostgreSQL's p99 at 38,100 a second read 1.7 s against 1.4 s, and its one worker's p99 at 20,000 a second 896 ms against 566 ms, on a ladder that reached 29,400 offered against 22,000.
  PostgreSQL's enqueue in batches of 1,000 read p99 79 ms against 53 ms, and SQLite's operator queries during processing 35 ms against 19 ms.
  A further group of p99s read 3 to 8 ms higher: SQL Server's one-job enqueue, fixed CPU work and future high-priority work, PostgreSQL's future high-priority work, and SQLite's controlled I/O, hot lane and hot concurrency key.
  Faster: SQL Server's drain, 78,614 against 50,575, and its one worker, 19,600 against 12,100; PostgreSQL's drain, 121,920 against 105,075, and its one worker, 24,200 against 19,988; and SQLite's p99 at 536 a second, 35 ms against 135 ms.
  The drains and throughputs on the other worker and namespace counts are new or changed scenarios, with no rc.17 reading beside them.
- **CockroachDB and YugabyteDB.** The PostgreSQL conformance suite passed on one-node CockroachDB, 2,159 tests with 36 skipped, and on one-node YugabyteDB, 2,172 with 23 skipped.
  On three nodes of each, a member was stopped while its jobs ran, twice, and the surviving nodes finished the work; failure and success stamps written through different nodes kept their order in all 60 pairs.
  This release publishes no throughput for them.
- **PostgreSQL and SQL Server versions.** The PostgreSQL conformance suite passed on 16, 17 and 19 as well as on 18, and the SQL Server suite on 2019 and 2025 as well as on 2022, with read-committed snapshot on and off; the release run and the benchmark are on PostgreSQL 18 and SQL Server 2022.
  Those suites ran on PostgreSQL 16.16, 17.12 and 19.0, and on SQL Server 2019 CU32 (15.0.4500.2) and 2025 CU10 (17.0.5035.5).
- **useacta.net.** The homepage states 38,100 fully executed, durably completed jobs per second on four PostgreSQL workers.
  The benchmark report is a page of the site.
- **Not done for this release.** The dashboard's manual accessibility pass (keyboard, a screen reader, zoom).
  The worker crash recovery how-to needs two worker processes, which the how-to runner does not start; the chaos runs above kill workers and reclaim their jobs.
- **Release record.** The run's bundle is `20261221T043956769Z-3aa2c169f06949f097263ba3c0ba8646`, and the `result.json` line of its `checksums.sha256` is `83a23428033310ec26e3a6afeb9e5a1569c1c52b8fb9a4cdb0937a61d310b3de`.
  The three-node run is `20261221T115125511Z-3c96a225b3a142489907e28e0f207fea`, and its line is `ffd5101335cd5d04ea93605e93e3e6dae5e5f06d576e1d50108b3359f7d37ad3`.
  Servers: PostgreSQL 18.6, SQL Server 2022 CU27 (16.0.4295.3), SQLite 3.54.0, CockroachDB 26.4.1, YugabyteDB 2026.1.3.1.
  The gates on `a070530c3`, each passed: the build, the formatter, the generated-file check, the fast suite, the three conformance suites and SQL Server's with read-committed snapshot off, the EF Core suite, Verify's own tests, every other runnable how-to, the Native AOT publish, the package smoke test, and the dashboard's unit, build, size and browser smoke checks.
  Two commits follow `a070530c3`, and neither touches the engine, a tool, or a file the run reads.
  The first changes text only: this documentation and the site, and beside them the step tables of two tutorials and the words or picture of two share cards.
  The second corrects one unit test, one host name, and one page name in the contributing guide's release checklist.
  The test, that a completion landing during the read wakes the waiter, let its recorded sleep end by the loop's poll delay, so a slow machine failed it while the engine answered correctly; the sleep now ends by the wake or by a 30-second guard.
  The start page's PostgreSQL connection string and the contributor setup name `127.0.0.1` in place of `localhost`.
  On the release machine, a Windows one, `localhost` reached a PostgreSQL container that Docker Desktop published on every address over IPv6, through a relay that held each request above 8 KB for 44 ms, and a connect by that name to a container published on `127.0.0.1` alone took 2 seconds.
  With both in place the build, the formatter, the generated-file check and the fast suite passed again.
  The first-run program of the README, the start page and `llms.txt` gains `j.AddCli()` in it, and was built and run as written on the rc.17 packages.
  GitHub's checks passed on the first commit; one job then failed on that unit test under the first `v1.0.0` tag, which was withdrawn with nothing published.
  They had not run on the second commit when these notes were written, and the packages are published from the tag only once every check is green on it.

## 1.0.0-rc.17

Tagged 2026-12-17.

rc.17 re-cuts the baseline once more on the way to 1.0.0, which freezes the data model, persisted codes, stored names, serialized payload contracts, and `/v1` HTTP API. It preserves `1.0.0-rc.16`'s `namespace Acta` while renaming `IServiceCollection.UseActa(...)` to `AddActa(...)` (EF Core's `DbContextOptionsBuilder.UseActa()` stays `UseActa()`), dropping the `Code` suffix on 31 public code enums (`EventCode` stays `EventCode`), and renaming `EntityCode` to `EntityKind`, alongside major throughput, latency, memory, package-size, and developer-experience improvements across PostgreSQL, SQL Server, and SQLite.

### What a consumer must change

**Drop and reprovision any earlier release-candidate database**: rc.17 cuts a new baseline schema across PostgreSQL, SQL Server, and SQLite, and nothing translates an earlier release-candidate cut. From 1.0.0 forward the schema is frozen and evolves strictly through additive migrations that keep rolling deployments working.

**Remove `Acta.Redis`**: the package is gone. Delete its package reference and the `UseRedisWakeup(...)` call. A worker learns of a job another process enqueued at its next poll, at most `JobsOptions.Advanced.SafetyPollInterval` later (1 second by default, 100 ms at the lowest); an enqueue in the worker's own process still wakes it at once. The public `IWorkerWakeup` interface stays.

**On SQL Server, recreate a producer's outbox table**: its three key columns (`idempotency_key`, `correlation_key`, `concurrency_key`) are `nvarchar` where an earlier candidate's were `varchar`, which would store a key outside the database's code page with `?` in place of its characters; `correlation_key` compares exactly, and the instants are `datetime2(3)`, both as the ledger's are. Drain the outbox, drop the table and create it again with `SqlServerMigrations.ApplyOutboxAsync` or the script `CreateOutboxScript` returns. The PostgreSQL and SQLite outbox tables are unchanged.

**Match the new occurrence key in SQL of your own**: a scheduled occurrence's key ends in the occurrence in UTC as ISO 8601, `sys.occurrence.{hash}.2026-11-26T02:00:00.0000000Z`. It ended in .NET ticks.

**Read a job tree's events job by job**: the events list no longer filters by lineage root. `ListEventsQuery.LineageRoot` and the `lineageRootJobRef` query parameter of `GET /v1/events` are removed, with the index on `events` that served them, which every job event wrote. `ListEventsQuery.Job` (`jobRef`) reads one job's timeline and `ListJobsQuery.Parent` (`parentJobRef`) lists a job's children. Every event still returns its `lineageRootJobRef`, and `events_view` keeps `lineage_root_job_id`, which no index leads with.

**Send ISO-8601 timestamps in HTTP query strings**: `fromUtc`, `toUtc`, `createdFromUtc` and `createdToUtc` take a date (`2026-12-11`) or a date and a time with an optional `Z` or offset (`2026-12-11T10:30:05Z`), read as UTC when it names no zone. Any other form answers 400 with `Query parameter '…' is not a valid ISO-8601 timestamp.`; before, a general parse read `11.12.2026` as 12 November and answered another day's rows. Encode a `+` offset as `%2B`.

**Keep the deployment version to 128 printable ASCII characters**: `JobsOptions.DeploymentVersion`, or the entry assembly's informational version when it is unset, is compared as text and stored in ASCII columns. A version that is empty, longer than 128 characters, holds a character outside printable ASCII, or starts or ends with a space now stops `jobs deploy` and a worker's start with a message that names the option; before, SQL Server cut or narrowed it and two builds could pass as one. A git SHA or a build tag is unaffected.

**Set `Max Auto Prepare=0` on PostgreSQL connection strings behind PgBouncer transaction pooling without prepared-statement support**: `Acta.Postgres` now defaults `Max Auto Prepare=64` on its connections when unset. Deployments behind PgBouncer earlier than 1.21 (or 1.21+ with `max_prepared_statements=0`) in transaction mode must opt out with `Max Auto Prepare=0` on the connection string.

**Move advanced worker, provider, and HTTP tuning knobs under `.Advanced`**: coordination, safety-override, and infrastructure tuning options moved off the primary options classes onto nested `Advanced` property groups (`JobsOptions.Advanced`, `SqlProviderOptions.Advanced`, `ActaEndpointOptions.Advanced`, and polymorphic `ActaDashboardOptions.Advanced`), and internal implementation toggles (`MaxDeadlockRetryAttempts`, `MaxReasonMessageLength`, `UseViteDevServer`, `ViteDevServerUrl`, `RemoteWakeJitter`, `MaxRemoteWakeJitter`) were internalized. Update code and any `IConfiguration` binding of your own that populates these options so moved properties live under `Advanced`.

**Update custom backoff policies for uniform 10% default jitter and removal of `Backoff.Range` / `exact`**: every `Backoff` factory and DSL expression now defaults to `10%` jitter, `Backoff.ToString()` always emits `~{percent}%`, zero jitter is expressed via `~0%` or `.WithJitter(0)`, `Backoff.Range(...)` is removed in favor of `Backoff.Exponential(...)`, and duplicate `x` or `~` clauses are rejected.

**Rename `IServiceCollection.UseActa(...)` to `AddActa(...)` and drop the `*Code` suffix on persisted enums**: update DI setup calls from `services.UseActa(...)` to `services.AddActa(...)` (`DbContextOptionsBuilder.UseActa()` in `Acta.EntityFrameworkCore` keeps `.UseActa()`). Drop the `Code` suffix on all public persisted enums in `Acta` (`JobStatus`, `JobPriority`, `JobKind`, `StepStatus`, `CheckpointKind`, `CheckpointStatus`, `AlertProfile`, `AlertSeverity`, `AlertKind`, `AlertDeliveryStatus`, `CalendarRole`, `CalendarStatus`, `DeadlineBehavior`, `DefinitionStatus`, `EventRecording`, `FiringFailurePolicy`, `LockKind`, `MisfireStrategy`, `NamespaceStatus`, `OutboxStatus`, `OverdueDecision`, `ScheduledDelivery`, `ScheduleEvaluationStatus`, `ScheduleExpireAction`, `ScheduleExpressionKind`, `ScheduleFullBehavior`, `ScheduleOrigin`, `ScheduleStatus`, `TenantRequirement`, `TenantStatus`, `WorkerStatus`) and rename `EntityCode` to `EntityKind`; `EventCode` keeps its name.

**Declare `ScheduledDelivery = ScheduledDelivery.Permanent` on scheduled jobs that carry state across firings**: `[Job.ScheduledDelivery]` now defaults to `ScheduledDelivery.PerOccurrence` instead of `ScheduledDelivery.Permanent`. By default, every admitted firing creates a fresh `JobKind.Occurrence` root job with its own steps, variables, children, retry budget, result, and retention (and `Schedule.JobRef` on `GetScheduleResponse` / `ListSchedulesItem` is `null`). Any scheduled job that carries durable state (such as a sync watermark variable) across firings, or whose tests read `Schedule.JobRef`, must explicitly declare `[Job("...", ScheduledDelivery = ScheduledDelivery.Permanent)]`.

**Use `"UTC"` or IANA zone ids on schedules and calendar previews**: `[Schedule(TimeZoneId = ...)]` (`ACTA0124`), `IWorkerBuilder.AddSchedule`, `CatalogRegistrar`, `ISchedules.UpsertAsync`, CLI `jobs schedule upsert`, `ICalendars.PreviewAsync`, and `GET /v1/calendars/{jobNamespace}/{calendarName}/preview` now enforce the same portable time-zone rule as calendar definitions: only `"UTC"` (or null/blank, which normalizes to `"UTC"`) and IANA zone ids such as `"Europe/Ljubljana"` are accepted, and platform-dependent Windows ids (`"Central European Standard Time"`) and `"localtime"` are refused.

**Replace `JobExecutionOptions` on `IJobs.CallAsync` with `(timeout, configure)`**: `JobExecutionOptions` is removed. Every `IJobs.CallAsync` overload now takes `(..., TimeSpan? timeout = null, Action<JobEnqueueOptionsBuilder>? configure = null, CancellationToken ct = default)`, matching `EnqueueAsync`, `WaitAsync`, and `ctx.CallChildAsync`: `await jobs.CallAsync(input, TimeSpan.FromMinutes(1), o => o.IdempotencyKey("k"), ct)`.

**Update `Acta.Testing` assertions for the split `ActaRunStatus` values**: `ActaRunStatus.Completed` and `ActaRunStatus.Rearmed` are replaced by distinct outcomes — `Succeeded`, `Cancelled`, `Failed`, `Retrying` (charged retryable failure re-armed for backoff), `Suspended` (signal, sleep, or child wait), `Paused` (`ctx.PauseAsync`), `Rescheduled` (`ctx.RescheduleAsync` / `RescheduleUntilAsync`), `Bounced` (budget-neutral concurrency-key, rate-limit, or missing-handler hand-back), and `NothingClaimed`.

**Remove assignments to `IJobContextAccessor.JobContext` and handle `SignalValueMissingException` on `SignalWaitOutcome<T>.ValueOrThrow()`**: `IJobContextAccessor.JobContext` is now getter-only (`{ get; }`; only the worker runtime populates the scoped holder), and `SignalWaitOutcome<T>.ValueOrThrow()` now returns non-null `T`, throwing `SignalValueMissingException` when a signal was raised presence-only without a payload (matching `JobOutcome<T>.ValueOrThrow()`; call `.ThrowIfTimedOut()` when checking a presence-only bounded wait).

**Address `ACTA0157` on discarded wait outcomes and `ACTA0151` on parking verbs inside third-party delegate wrappers**: `ACTA0157` warns when a call returning `SignalWaitOutcome`, `SignalWaitOutcome<T>`, `JobOutcome`, `JobOutcome<T>`, `ChildrenWaitOutcome`, `MapOutcome<TKey>`, or `MapOutcome<TKey, TResult>` is discarded without calling `.ThrowIf*()`, `.ValueOrThrow()`, or assigning/returning the outcome (use explicit `_ = await ...` when intentionally ignoring it). `ACTA0151` now also warns when a lambda or local function passed to an external delegate wrapper (such as Polly) invokes a `JobContext` parking verb (`SleepAsync`, `SleepUntilAsync`, `WaitSignalAsync`, `WaitChildAsync`, `CallChildAsync`, `WaitChildrenAsync`, `MapAsync`, `RescheduleAsync`, `RescheduleUntilAsync`, `PauseAsync`).

**Note value-only equality on entity refs**: `JobRef`, `AlertRef`, and `WorkerRef` now compare `Equals`, `==`, `!=`, and `GetHashCode()` by `Value` (`Guid`) alone (matching `JobHandle`), so a bare `JobRef` and an `@ledger`-addressed `JobRef` for the same UUID compare equal in sets and assertions while preserving `.Ledger` and `ToString()` (`job_...@eu`) for routing and `LedgerMismatchException` checks.

**Expect `JobKind.Occurrence` on per-occurrence roots**: the root a schedule creates for one occurrence of a `PerOccurrence` definition (now the default) stores kind `occurrence` (30) instead of `ordinary`, and `ck_jobs_occurrence_schedule` sets `jobs.schedule_id` on exactly that kind. A `kind=ordinary` filter no longer lists these roots: filter `kind=occurrence` for them, and handle the new value where code switches on `JobKind`.

**Handle `Unspecified = 0` on public enums**: `Unspecified = 0` was added to `ContractDriftMode` (rejected at startup if explicitly set to `Unspecified` / `default`), `ControlAction`, `EnqueueRejectionReason`, `EnqueueJobAction`, `AlertSendStatus`, `DbProvider`, and `ActaRunStatus` so default-initialized values never silently alias a meaningful domain state. Exhaustive `switch` expressions on those enums must handle the `Unspecified` member.

**Read raw payload downloads as `application/octet-stream` with `X-Acta-Payload-Format`**: `GET /v1/jobs/{jobRef}/input`, `GET /v1/jobs/{jobRef}/result`, and `GET /v1/jobs/{jobRef}/checkpoints/{checkpointKind}/{checkpointName}/value` now always stream stored payload bytes as `application/octet-stream` with `X-Acta-Payload-Format` naming the format id (`1` for UTF-8 JSON bytes, `2` for raw bytes, `128..255` for custom formats), removing dual-content-type `200` responses so every OpenAPI client generator emits a single clean binary stream type. Cross-origin browser deployments reading payload downloads must expose `X-Acta-Payload-Format` via `Access-Control-Expose-Headers`.

**`ChildJobHandle<TResult>` return from `ctx.EnqueueChildAsync<TInput, TResult>`**: `ctx.EnqueueChildAsync<TInput, TResult>(name, JobCall<TInput, TResult>, ...)` now returns `Task<ChildJobHandle<TResult>>`, where `ChildJobHandle<TResult>` derives from `EnqueueJobResponse`, so callers can pass the handle directly to `ctx.WaitChildAsync(child)`, `ctx.GetChildResultAsync(child)`, and `ctx.TryGetChildResultAsync(child)` without repeating `<TResult>`. Note two subtle call-site changes: an existing `await ctx.WaitChildAsync(child)` now binds to the typed overload (which also reads and decodes the child's result, surfacing deserialization errors if the result cannot decode), and heterogeneous arrays combining `ChildJobHandle<T>` values of different `TResult` types must be typed as `EnqueueJobResponse[]` (or cast to the base type). Code returning the task directly as `Task<EnqueueJobResponse>` should await it or declare `Task<ChildJobHandle<TResult>>`.

**Pass `ct:` (not `cancellationToken:`) when naming the cancellation token on provider migration and outbox helpers**: `{Postgres,SqlServer,Sqlite}Migrations.{ApplyAsync,ApplyOutboxAsync}` and `{Postgres,SqlServer,Sqlite}OutboxStagingExtensions.AddToActaOutboxAsync` rename their trailing `CancellationToken` parameter from `cancellationToken` to `ct` to match the rest of the Acta surface (positional callers are unaffected; callers passing `cancellationToken: ...` by name, including calls written per `1.0.0-rc.15`'s `SqliteMigrations.ApplyAsync` note, update to `ct: ...`).

**Replace `ctx.RunStepWithCheckAsync` with a lookup inside the step's body**: the three `RunStepWithCheckAsync` overloads are removed, and with them the `found` outcome of the `acta.steps` meter and the `check` guard a deploy reports for a step. Every step body is handed `step.IdempotencyKey`, which stays the same across a retry, a crash, a reclaim and a restart, so a provider that deduplicates takes it as the key, and a provider that can only be searched is asked by it before the body acts: `ctx.RunStepAsync("charge-card", async step => await bank.FindChargeAsync(step.IdempotencyKey, ct) ?? await bank.ChargeAsync(order.Amount, step.IdempotencyKey, ct))`. The lookup now runs on a first pass too. A wait inside such a body is no longer refused: the resume runs the body again up to the wait, as in any ordinary step.

**Set `MaxConcurrentExecutors` where a worker must cap concurrency, and `MinConcurrentExecutors` too for a fixed pool**: a worker left unset starts at `MinConcurrentExecutors` (`clamp(ProcessorCount * 4, 8, 64)`) and scales up to `MaxConcurrentExecutors` (`clamp(ProcessorCount * 16, 32, 256)`), doubling while every claim comes back full and the doubling finishes a fifth more handlers a second, taking back a doubling that did not, and returning to `MinConcurrentExecutors` when it runs out of work. `MaxConcurrentExecutors` is now a pure ceiling rather than fixing the starting count: lowering it below the default `MinConcurrentExecutors` clamps the starting pool down to match, while setting `MinConcurrentExecutors` and `MaxConcurrentExecutors` to the same value gives a fixed executor count from startup. Each change logs one `changed its executors` line, at Debug, or at Information for a doubling taken back. `PrefetchSlots` arms only on a worker using every executor it may.

**Raise a driver or `Microsoft.Extensions.*` pin that is below the new floors**: the packages build against `Microsoft.Extensions.*` and `Microsoft.Data.Sqlite` 10.0.16 and `Npgsql` 10.0.4; `Microsoft.Data.SqlClient` stays 7.1.2. Each is a floor with no upper bound, so a host that pins one of them lower raises its pin, and a host with no pin of its own moves with the package.

**`JobHandle<TResult>` is now `sealed`**: consumer code that subclassed `JobHandle<TResult>` must wrap or compose it instead; all concrete leaf types across the shipped packages are now sealed.

**Use exact weekday names and IANA zone ids in calendar definitions**: calendar definition v1 freezes stricter compiler validation so stored definitions behave identically across hosts. Weekdays must be exact English names `Monday` to `Sunday` (other casing such as `"monday"` or `"FRIDAY"` is now refused), `timeZone` accepts only `"schedule"`, `"UTC"`, or an IANA id such as `Europe/Ljubljana` (Windows ids, `"localtime"`, and blank/padded strings are refused, matching schedules and calendar previews), duplicate JSON member names and lone UTF-16 surrogates are refused by path, canonical stored bytes are capped at 64 KB, and unreachable `business-day` `nth` values for `week`, `month`, and `quarter` periods are refused at compile time.

**Replace `Cron.*` constants with explicit cron strings**: `static class Acta.Cron` has been removed. Pass the five- or six-field cron string directly to `[Schedule]` or `AddSchedule` (for example `Cron.Every5Seconds` → `"*/5 * * * * *"`, `Cron.Every15Seconds` → `"*/15 * * * * *"`, `Cron.EveryMinute` → `"* * * * *"`, `Cron.Every5Minutes` → `"*/5 * * * *"`, `Cron.Hourly` → `"0 * * * *"`, `Cron.Daily` → `"0 0 * * *"`, `Cron.Weekly` → `"0 0 * * 0"`, `Cron.Monthly` → `"0 0 1 * *"`), or use a plain interval (`"5s"`, `"5m"`, `"1h"`).

**Update code relying on `record` semantics on response, item, and wait-outcome DTOs**: read/control response and page-item DTOs (`Get*Response`, `List*Item`, `List*Response`, `ExplainJob*`, `GetJobLineageMapResponse`, `GetJobLineageMapNode`, `GetJobLineageMapChild`, `GetJobLineageMapStep`, `GetJobLineageMapWait`, and the framework-gated `ChildrenWaitOutcome` / `SignalWaitOutcome` / `MapOutcome` / `MapItemOutcome` hierarchy matching `JobOutcome`) are now immutable `sealed class` / `class` types with identical public constructors and `{ get; init; }` properties. All value primitives (`JobRef`, `AlertRef`, `WorkerRef`, `Backoff`, `JobPayloadFormat`, `CalendarWindow`, `JobCall`, `JobContract`, `TriggeringSchedule`, `StepContext`, `JobHandlerOutput`, `JobLookup`, `NoInput`, `WorkerWakeupChannel`), lookups (`CalendarLookup`, `ScheduleLookup`, `TagFilter`, `TagInput`), queries (`List*Query`, `GetOverviewQuery`, `GetDefinitionPerformanceQuery`), requests and options (`EnqueueJobRequest`, `UpsertScheduleRequest`, `GetJobLineageMapOptions`), descriptors/policies (`JobDescriptor`, `JobDescriptorManifest`, `ScheduleDescriptor`, `DefinitionPolicyOverrides`), handles (`EnqueueJobResponse`, `JobHandle`, `ChildJobHandle`), alert transport payloads (`AlertNotification`, `AlertTarget`), test reports (`ActaAdmissionReport`, `ActaRecoveryReport`), and small read-value tuples (`ListTagsItem`, `GetLedgerResponse`, `ListLedgersItem`, `GetDefinitionPerformanceBin`, `GetDefinitionPerformanceExecutions`, `RegisterTenantResponse`) remain `record` / `readonly record struct`. For the converted classes, `with`-expressions and positional deconstruction no longer compile, and behaviors that still compile now follow reference-type semantics: `==`/`!=` and `Equals` compare references rather than property values, `IEquatable<T>` is removed, `GetHashCode()` is reference-based (affecting `HashSet<T>`, `Dictionary<T, _>`, and `Distinct()`), and `ToString()` returns the type name rather than formatted members.

**Catch `OutboxSourceNotLocalException` around `IJobs.Outbox.ListQuarantinedAsync`**: on a host that registered no outbox relay for the namespace the listing throws the new `OutboxSourceNotLocalException`, an `ActaException`, where it threw `InvalidOperationException`. `GET /outbox/{jobNamespace}/quarantined` answers 409 for that alone: any other fault of the listing is a server error, where it was a 409 that carried the exception's text.

**Read a step's `StartedExecutionNumber` as nullable, and expect no row for an ordinary step that has not succeeded**: an ordinary step is stored once, when it succeeds, so `ListJobStepsItem.StartedExecutionNumber` is `long?`, `startedExecutionNumber` of `GET /jobs/{jobRef}/steps` can be null, and `steps_view.started_execution_number` can be NULL. It is set for an at-most-once step, which is still written when it starts, and null for an ordinary one, whose `RecordedExecutionNumber` names the execution that stored it. A step list no longer shows an ordinary step as `pending` while its body runs, after its body threw, or while it waits: the step appears when it has succeeded.

**Keep handler alert keys out of `sys.` and `auto:`**: `ctx.AlertAsync` and `ctx.ResolveAlertAsync` throw `ArgumentException` for a deduplication key that starts with either, which Acta's own alerts hold. Such a key folded into, or closed, an alert Acta keeps. `AlertAsync` also refuses a severity that is `Unspecified` or no defined value.

**Do not pass `JobPayload.None` to `UpdateInputAsync`**: it throws `ArgumentException`. The update was stored, the job's handler then had no input to read, and no later update could give it one.

### Additions

- **OpenTelemetry traces:**
  - Acta makes spans on the activity source `Acta`, which an application adds with `AddSource("Acta")`: `enqueue <job name>` for an enqueue, `execute <job name>` for each attempt whose handler runs, and `step <step name>` for each step whose body runs. Each carries `acta.job.ref`, `acta.job.name` and `acta.namespace`; an attempt adds `acta.execution.number` and `acta.outcome`, a step `acta.step.name`. A failed attempt or step has the status Error and records the exception.
  - A job enqueued with no correlation key stores its enqueue span's traceparent as that key, children inherit it as they inherit any key, and each attempt is a child of the span the key names, so a job tree is one trace under the request that started it. A key the application gives is kept. A job staged in an outbox stores the traceparent of the span it was staged under. Nothing is made or stored until the source is listened to, and the system jobs make no spans. The operator guide's "Traces" lists the rules.

- **Health check:**
  - `builder.Services.AddActaHealthChecks()` adds a check named `acta` to the host's .NET health checks: Healthy while work moves, Degraded when a job is due and no worker is alive, the oldest due job has waited over a minute with nothing executing or over five minutes, or a schedule is more than five minutes overdue, and Unhealthy when the ledger does not answer or a worker of this host has gone two heartbeat intervals with no answered beat. Its data are the overview's numbers, and `failureStatus` and `tags` shape the registration ([health check](./operator-guide.md#health-check)).
  - `Acta` references `Microsoft.Extensions.Diagnostics.HealthChecks`, which ASP.NET Core already carries.

- **Developer experience and embedded hosting:**
  - `ActaHost.StartAsync(...)`, `SqliteActaExtensions.OpenSqliteAsync(...)`, `SqliteActaExtensions.OpenSqliteEphemeralAsync(...)`, `IActaBuilder.UseSqliteFile(...)`, and opt-in `IActaBuilder.AddCli()` reduce boilerplate for embedded single-process hosts and tools.
  - Programmatic production migration and catalog deployment via `host.MigrateActaAsync(force, ct)`, `host.DeployActaAsync(force, dryRun, ct)`, `services.MigrateActaAsync(...)`, `services.DeployActaAsync(...)`, `ActaHost.MigrateAsync(...)`, and `ActaHost.DeployAsync(...)` let C# migration runners apply schema migrations and deploy worker catalogs without `AddCli()`, returning an `ActaDeployment` with applied migration names, `DryRun`, and per-namespace `ActaNamespaceDeployment` details (`IsOlder`, `CurrentDeploymentVersion`, `Added`, `Changed`, `Unchanged`, `Undeclared`, `Paused`). Startup and deploy diagnostics now log at `Warning` when `MigrateOnStartup = true` skips a namespace previously deployed via `jobs deploy` / `DeployActaAsync` (`StartupDeploySkipped`), and when a committed deploy changes definitions or schedules without changing `DeploymentVersion` (such as Docker builds that strip `.git` without setting `SourceRevisionId`).
  - `services.AddActa(...)` is now composable across modules on the same `IServiceCollection` in any call order, accumulating workers, namespace overrides, pipeline behaviors, `DoNotRetry<T>()`, peer ledgers, and `AddCli()` onto one shared builder while still failing immediately on duplicate durable providers, duplicate worker namespaces, or duplicate ledger names.
  - `[JobContract("namespace", "job-name")]` (`JobContractAttribute`) registers a source-generated, Native AOT-safe contract via `JobManifestRegistry.RegisterContract(...)` so enqueue-only hosts can enqueue typed inputs without referencing worker assemblies.
  - Code-first startup schedule registration via `IWorkerBuilder.AddSchedule` / `AddCalendarSchedule` (both `jobName` and `<TInput>` overloads) and `ScheduleOptions` lets hosts declare cron, interval, and calendar schedules from `IConfiguration` or feature flags alongside `[Schedule]` attributes with full startup validation, orphaning on omission, and zero-reflection Native AOT default-input generation for default-constructible inputs.
  - Runtime dynamic recurring schedules (`ScheduleOrigin.Declared` / `Dynamic`, `ISchedules.UpsertAsync`, `UpsertAsync<TInput>`, `UpsertCalendarAsync<TInput>`, `RemoveAsync`, `RemoveAsync<TInput>`, `DynamicScheduleOptions`) support per-tenant and per-schedule input payloads on `PerOccurrence` definitions, suspended-tenant admission gating, pause-preserving updates, hard-delete removal (`schedule.upserted` / `schedule.removed` events), deploy isolation against code-declared schedules, and `jobs schedule list|get|upsert|remove` CLI subcommands.
  - `IActaTestHost` adds `RunToCompletionAsync(...)`, `DrainAsync(...)`, and smart `ForceDueAsync(job, ct)` (rewinding whichever group-wait deadline, bounded signal/child wait expiration, pending sleep timer, or `next_run_at_utc` the job is currently parked on) for deterministic test execution.
  - Added ergonomic overloads and reads: parameterless `ctx.RunStepAsync(name, Func<Task>)` and `ctx.RunStepAsync<TResult>(name, Func<Task<TResult>>)`, typed `ChildJobHandle<TResult>` overloads for `ctx.WaitChildAsync`, `ctx.GetChildResultAsync`, and `ctx.TryGetChildResultAsync`, `ctx.TryGetVariableAsync<T>`, `IJobs.TryGetInputAsync<TInput>`, `IJobs.TryGetVariableAsync<T>`, and `IJobs.TryGetStepResultAsync<TResult>`, default `AlertSeverity.Warning` on `ctx.AlertAsync(...)`, `JobEnqueueOptionsBuilder.IdempotencyKeyFor(...)` and `.Batch(...)`, and optional `query = null` on `IJobs.ListAsync` as well as all nine domain `ListAsync` / `GetOverviewAsync` methods (`ISchedules`, `IDefinitions`, `IWorkers`, `IAlerts`, `ITenants`, `INamespaces`, `ICalendars`, and `ILedger`).
  - `ctx.RunWithLockAsync(key, held => ...)` hands the action its lock. `held.FencingToken` is a number that grows from one holder to the next, for a write to a table of your own: kept in the row and checked in the `UPDATE`, it refuses a write that arrives after the lock was taken over ([a late write to a table of your own](./developer-guide.md#a-late-write-to-a-table-of-your-own)). `() => ...` works as before.
  - Keys are any text: an idempotency, concurrency, lock, alert deduplication, or correlation key is handled as a person's name is, trimmed of surrounding whitespace and otherwise kept and compared exactly, with no case folding or normalization, on every provider, at most 128 UTF-16 units (64 for a correlation key). Only an empty key, a control character such as a tab or a line break, and an unpaired surrogate are refused. SQL Server stores key columns as `nvarchar` with `Latin1_General_100_BIN2_UTF8`, and the OpenAPI key schemas keep their length limits and state the rule in their descriptions instead of a pattern. Runtime durable names (steps, variables, signals, timers, child names) and data names (lanes, tenants, schedules, tags) now accept `.`-separated `[a-z0-9][a-z0-9_-]*` segments (leading digits and interior underscores allowed, no trailing `-` or `_`, max 128 chars, `sys` and `sys.` reserved), while namespaces (64 chars) and ledger names (16 chars) remain strict `[a-z][a-z0-9-]*`.
  - A job's input and result types may be named in any script: the generator no longer reports ACTA0103 for a letter outside ASCII in a contract type, its namespace or a type argument, registration refuses only a name longer than 512 characters, and SQL Server stores `definitions.input_type_name`, `definitions.result_type_name` and `workers.host_name` as `nvarchar`, so a type or a machine named outside the database's code page is stored whole.
- **Native AOT and package lightness:**
  - `Acta.Generators` emits AOT-safe `JsonConverter<TArgs>` codecs (registered via `GeneratedJsonMetadata.Register<T>`) for multi-parameter `[Job]` handlers, including nested nullable reference types such as `List<string?>` and `Dictionary<string, string?>?`.
  - Split repository-internal generators into a non-packable `Acta.Generators.Internal` project so consumer packages ship only `Acta.Generators.dll`.
  - Split `Acta.AspNetCore` request and response `JsonSerializerContext` metadata (substantially shrinking `Acta.AspNetCore.dll`), hardened `docs/reference/openapi.json` (RE2-safe patterns, single `application/octet-stream` `binary` payload downloads with `X-Acta-Payload-Format`, closed standard JSON Schema `enum` on all code schemas — strict SDKs should regenerate or tolerate additive `1.x` values as documented in `docs/operator-guide.md`, optional `bearerAuth` + `X-Acta-Ledger`/`X-Acta-Control` headers, named `JsonValue`, deduplicated response components, `default` error response, and `externalDocs`), and added a strictly valid OpenAPI 3.0 companion at `docs/reference/openapi-3.0.json` preserving sibling descriptions beside `$ref` via `allOf` and explicit `type` beside `nullable: true`.
  - Rewrote `docs/reference/calendar-definition.schema.json` (and identical `site/schemas/calendar-definition-v1.json`, served with CORS and revalidation headers) using portable Draft 2020-12 `if`/`then` closed `$defs` without `unevaluatedProperties` or `oneOf`, raised calendar nesting depth from `8` to `16`, clamped `9999-12-31` in weekly availability overrides and excluded ranges, and added keyword allow-list, seeded differential fuzzing, and frozen 1.0 hash/occurrence guards.
  - Internalized code-manifest, syntax/limit, `BytesJobPayloadSerializer`, and ingress JSON-depth plumbing types from the public surface, hid source-generator bridge types from IDE completion via `[EditorBrowsable(EditorBrowsableState.Never)]`, and kept `Acta.AspNetCore` strictly on the public `Acta` SDK surface without `InternalsVisibleTo`.
- **HTTP `/v1` API and Dashboard:**
  - Added `GET /v1/jobs/{jobRef}/explain`, `GET /v1/jobs/{jobRef}/lineage`, `GET /v1/jobs/{jobRef}/status`, `POST /v1/jobs/batch` (mapping same-batch duplicate idempotency keys to `400 Bad Request` and guard rejections to `409 Conflict`), `PUT /v1/schedules/{jobNamespace}/{jobName}/{scheduleName}` (`201 Created` / `200 OK` with `Location`), `DELETE /v1/schedules/{jobNamespace}/{jobName}/{scheduleName}`, and `origin` / `tenantName` filters on `GET /v1/schedules`.
  - Top-level `app.MapActa(..., o => o.LocalOnly = false).RequireAuthorization()` and `app.MapActaApi(..., o => o.LocalOnly = false).RequireAuthorization()` validate chained authorization at host startup, while nested route groups continue honoring outer-group authorization at runtime and fail closed when unprotected.
  - Added `ActaEndpointOptions.Advanced.LedgerRequestTimeout` (capped at `TimeSpan.FromMilliseconds(int.MaxValue)`), `LedgerHttpHandler` (`MapActa` and `MapActaApi` reject any `SocketsHttpHandler` or `HttpClientHandler`, including inside `DelegatingHandler` chains, with `AllowAutoRedirect = true` or `UseCookies = true`), and `PropagateLedgerTraceHeaders` for peer-ledger forwarding.
  - `PUT /v1/jobs/{jobRef}/tags/{name}` accepts an empty body for presence-only tags, `PUT /v1/jobs/{jobRef}/input` resolves the job once by id, enqueue endpoints normalize `NextRunAtUtc` to UTC and propagate the authenticated operator, `POST /v1/calendars/{jobNamespace}/{calendarName}/publish` returns `422 Unprocessable Entity` when a candidate availability calendar cannot intersect a bound schedule, and per-ledger permission probes isolate `IHttpContextAccessor` and forward `ITlsConnectionFeature` without mutating the live request.
  - The dashboard handles `201 Created` and `422 Unprocessable Entity` API responses cleanly, shows schedule origin badges/filters, tenant chips, read-only per-schedule inputs, and dynamic schedule removal, validates `24:00` window ends and sub-minute windows (`["09:00:00", "09:00:30"]`) while restoring untouched calendar draft text when a visual edit returns to its starting state, and replaces `@tanstack/svelte-virtual` and `rollup-plugin-license` with lightweight native virtual-row scrolling.
  - A job's lineage diagram grows by selection: selecting a child opens its children in a column beside it and keeps the columns before it, the job's three nearest ancestors stand as capsules to its left with a count of the earlier ones, each column has a heading, and each capsule ends in how long its job has run. `GetJobLineageMapChild.HasChildren` (`hasChildren` in `GET /v1/jobs/{jobRef}/lineage`) says whether a child has children of its own, and the diagram marks such a child before it is selected.
- **Entity Framework Core:**
  - Added bare-input `db.Enqueue<TInput>(input, configure)` and `db.Enqueue<TEntity, TInput>(entity, e => input, configure)` overloads on `ActaDbContextExtensions` under both `UseActa()` and `UseActaOutbox()`, and copied loaded navigation property references onto the `Saved` entity snapshot passed to `db.Enqueue(entity, e => ...)` callbacks (note that related entities also newly inserted in the same `SaveChangesAsync` receive their database-generated keys on the live objects only after commit, so read the foreign key on the root entity snapshot instead).
  - `UseActa()` batches multiple jobs staged in one `SaveChangesAsync()` into contiguous FIFO collision-free `EnqueueJobsAsync` waves, preserving RC16 same-save idempotency deduplication and batch row/payload ceilings.
  - `UseActaOutbox()` resolves `IJobPayloadSerializerRegistry` from DI so Native AOT JSON contexts and custom payload formats work seamlessly in outbox producers.
- **Runtime engine performance and hardening:**
  - An ordinary step is one database write, the one that stores its success; it was two, a start and a record. A later execution still reads the job's steps once before its first step and answers the recorded ones from that read. An at-most-once step keeps its start and its record.
  - A step's idempotency key is made from the job's UUID, the step's name and the count of the job's state resets, and for an at-most-once step also from the execution that started it. `ctx.ResetStateAsync` adds one to the count, kept as a `sys.reset` checkpoint of the new kind `reset` (70) that no read of a job's checkpoints lists, so every step after a reset has a new key, the same step in the same execution included; that step kept its key before.
  - Added opt-in worker prefetch (`JobsOptions.Advanced.PrefetchSlots`, defaulting to `0` so workers never over-claim beyond free executors by default; configurable up to `64` with stale hand-back and idle sweep), a lock-free O(1) in-flight job counter, timer-free `Task.Yield()` burst coalescing in `WorkerFinalizer` (zero `Task.Delay` timers), lightweight `AsyncWakeSignal`-based `InProcessWakeup`, unkeyed enqueue coalescing with provider-aware writer caps (keeping keyed enqueues isolated outside the batcher), lazy per-job deadline timers, zero-boxing row projections, chunked execution-fenced batched `MapAsync` child fan-out (`enqueue_jobs` parent execution fencing across PostgreSQL, SQL Server, and SQLite), execution-fenced single-seek replay preloads (`GetJobStepState`, `ListJobChildLatches`), and batched event retention sweeps.
  - Unified `jobs_state -> jobs -> alerts` lock ordering across `RaiseAlert` and `AcquireLock`, and added 64-level JSON nesting-depth validation at the HTTP ingress boundary.
  - `JobsOptions.Advanced.SafetyPollInterval` accepts values down to 100 ms; the floor was 1 second. A worker that shares no wakeup with the process that enqueues finds new work at its next poll, so a shorter poll picks it up sooner and asks the database that much more often when idle. The default stays 1 second, and a failed claim or admission pass still waits at least a second before it tries again.
- **Database provider optimizations:**
  - *Every provider:* `ix_events_alertable` indexes the events the alert projector reads, failures and the successes past a first attempt, so the first-attempt success most attempts end in enters no index; SQL Server, which takes no `OR` in an index filter, splits it into `ix_events_alertable_failures` and `ix_events_alertable_successes`, which `ListAlertableEvents` merges in cursor order. A completion takes its alert check from the worker's definition rather than the `definitions` row, and on PostgreSQL and SQL Server a plain batch takes each job's definition, tenant, and recording level from its claim, so it reads no `jobs` row.
  - *PostgreSQL:* `enqueue_jobs` plain fast path and key-ordered inserts, pooled `NpgsqlConnection` defaults (`Max Auto Prepare=64`, `No Reset On Close=true`) with narrow `0A000` (`RevalidateCachedQuery`) rolling-deploy retry, `events` clustered on `pk_events (namespace_id, created_at_utc, event_id)` (dropping redundant `ix_events_namespace_created`) while preserving `ix_events_namespace_timeline` and stored `lineage_root_job_id` on root job events, native PostgreSQL heap/autovacuum storage parameters applied on migration by parameter-key presence (preserving custom DBA `reloptions` overrides while keeping baseline migrations free of `DO $$` blocks for CockroachDB and YugabyteDB), `PurgeOrphanedSchedules` slot-schedule guard, and `sys.alerts` poison retention isolation.
  - *SQL Server:* `jobs_state`, `events`, `steps`, and `checkpoints` `LOCK_ESCALATION = DISABLE`, `OPTIMIZE_FOR_SEQUENTIAL_KEY = ON` on every index and primary key, `jobs.job_id` drawn from one of 64 ranges by session so concurrent enqueues append to separate pages, `FILLFACTOR = 80` on the random-keyed `ux_jobs_ref`, `events` clustered on 4-column `pk_events (worker_id, namespace_id, created_at_utc, event_id)` with `ROW`-compressed `ix_events_namespace_created` and `ix_events_namespace_timeline` plus stored `lineage_root_job_id` on root job events, `ROW` compression across `events` data and secondary indexes, `definitions.manifest` widened to `NVARCHAR(MAX)`, resolve-once `@routes` / `@p_has_tags` / O(N) `MERGE ... OUTPUT` enqueue routines that deduplicate keyed writes on the unique index alone, retrying a lost new-key race as `51205`, shared zero-copy `DbParams.OwnedBytes`, `ROWLOCK` batched event retention, and streamlined `ClaimJobs` and `CompleteExecutions`.
  - *SQLite:* Persistent serialized writer (`SqliteWriteSlot`) with prepared-command cache, off-pool `acta_error` validation (eliminating pooled UDF races), WAL PRAGMA tuning with strict `PRAGMA synchronous = FULL` unconditionally enforced, O(N) heartbeat, and `WITHOUT ROWID` on narrow composite-key tables (`deployments`, `locks`, `tags`).
  - *PostgreSQL and SQL Server:* a connection string that sets no connection timeout waits 30 seconds for a connection instead of the driver's 15, which also covers the wait for a free connection in a full pool. A timeout in the string is kept. On SQL Server, Acta and an application that share a string with no `Connect Timeout` now hold a pool each.
- **Verification and release tooling:**
  - Wired the end-to-end `schema-upgrade` additive migration scenario across PostgreSQL, SQL Server, and SQLite in `Acta.Verify`, added `Acta.Emit` delta existence guards, enforced `Acta.Generators.Internal` non-leakage in `tests/PackageSmoke/run.ps1`, and added the standalone `competitive-parity` 40-slot profile, the fifteen-minute `endurance`, whose jobs make every durable write a handler can make, the `ten-steps` and `hundred-steps` checkpoint-heavy ladders, `ten-children-2-workers`, which runs parent and child work on two workers that share a namespace, storage-footprint telemetry, per-trial deadlock counts, and the `ab` benchmark suite.
  - Acta Verify's verdict rests on correctness alone, so a correct run passes on a small machine and on a large one, each with its own numbers. A ladder finds the highest rate the machine holds, to about 5%, from one written starting rate, and a headline holds it again for 120 s. Overload is three times what the workers were seen to complete. `acta-verify compare` is what shows a slower release.
  - Every trial's ledger is also checked for a sleep or a wait that ended before it was due, and for a laned job that ended before the one ahead of it.
  - The wait for a quiet disk before each scenario, the trial at four times a held rate and the `soak` scenario are gone.
  - Acta Verify runs `pg` on a PostgreSQL server of your own when `ACTA_VERIFY_PG` holds its administration connection string, with no Docker on the machine: each unit creates and drops a database of its own, the server's settings are read and never set, `database-crash` does not run there, and the plan and the report say so. `tools/Acta.Verify/aws` holds the CloudFormation templates and a runbook that rent such a server, RDS for PostgreSQL, and a box to run from for a few hours, driven from a terminal through a sign-in that can start and stop that one stack: no access key, a database password AWS makes and keeps, and a timer that deletes both.

### Fixes

- The dashboard shows a worker's executors as the most it may run. A worker left unset starts lower, and the pages named its ceiling as if it ran that many.
- On Azure SQL Database, and on SQL Server 2025 with optimized locking on, the claim, the lease renewal, the dead-worker mark, the expired-lock sweep and the state reset skip a row another transaction holds, as they do elsewhere. The sweep and the reset waited for it there.
- On SQL Server, an outbox claim takes a row whose due time is the current instant. The stored time is rounded to the millisecond, so a row requeued just before could wait for the relay's next pass.
- A list filter refuses the code `unspecified` with a 400, and `InvalidQueryException` in code. No stored row carries it, so it answered an empty page.
- `POST /v1/calendars/{jobNamespace}/{calendarName}/archive` takes a call with no body, as every control whose members are all optional does. It answered 415.
- The OpenAPI documents state more of what the server refuses: the limits of a schedule upsert, the 512 characters of every `reasonMessage`, the shape of a job or worker ref in a filter, and the length of an idempotency or correlation key in one. `unspecified` is gone from their enums: no request may send it, and an answer holds it only for a code the host does not know, which a client reads as any code it does not know itself.
- Behind a host that guards the dashboard with its own cookie sign-in, a lapsed session ends the dashboard's session: it shows "Session ended" and asks for a reload, as it does on a 401. Such a host answers a call with a redirect to its sign-in page, which the dashboard followed and read as a broken answer, so every panel showed an error until someone reloaded.
- On PostgreSQL, CockroachDB and YugabyteDB, every write locks a job's state row before the job's signal or child checkpoint. Two workers that landed a child and the suspension of the parent waiting on it at the same instant could deadlock: the server broke the deadlock after a second and the write repeated, so parent and child work on more than one worker stalled a second at a time. A clear or a raise of a signal at the instant its job is restarted no longer deadlocks either.
- On every server database, a completion batch that finishes a child locks its own jobs and the child's parent in one order, by job id. It locked its own jobs and then the parents, so two workers that each completed one job and finished a child of the other's deadlocked: the server broke the deadlock and the write repeated, and parent and child work on more than one worker ran seconds late. A child's parent is now held for the whole batch, so the children of one parent finishing on several workers land one batch after another.
- On CockroachDB, a statement that locks several rows takes them in one order. The server ignores the sort of a locking read once a table is split into ranges, so concurrent batches that shared jobs, parents, lanes or schedules could deadlock: the server broke the deadlock and the write repeated.
- On CockroachDB, raising, resolving, delivering and deleting one alert at the same instant no longer deadlocks once the alerts table is split into ranges. Such a write could take an index entry while it waited for the alert itself; it now locks the alert first.
- On SQL Server, the alert delivery pass reads only the alerts that are due: those waiting for a first send or a retry, and those whose reminder instant has come. It read the index entry of every alert the namespace holds, once a minute, so the pass grew with the alerts kept inside retention.
- The alert delivery pass reads on past the alerts of a channel that does not answer. It read one page of the oldest due alerts and left that channel's alerts due, so a page of them on one dead channel kept the alerts of every other channel of the namespace from being sent.
- Slack alerts: the title and the message are escaped, so failure text cannot ping `<!channel>` or show a disguised link. An endpoint that is no `http` or `https` URL is a permanent failure with a warning; on Linux a path such as `/services/...` threw on every pass. An answer Slack refuses logs a warning with the channel, the status and the alert. The transport sends through a client of its own: it took an `HttpClient` the application registered, so a scoped one failed scope validation at start and one with default headers sent them to the webhook's host.
- On SQL Server, acknowledging or resolving an alert reads its id from the index and then locks the row by its primary key. It locked the index entry first, so it could deadlock with a delete that held the row, as retention does.
- A rate override reaches the other definitions on a rate meter only when the edited definition has a rate, declared or overridden. An edit to a definition with no rate, named like a meter, cleared the rate override of the definitions on that meter.
- A permanent job its handler fails after its definition was retired lands Failed with the handler's reason. It landed Cancelled as a retired definition's job.
- The warning for a handler that ignores its timeout names the job. It named it `?`.
- A host that forwards a request to another ledger passes on the `Content-Encoding` of that ledger's answer. It sent a compressed body on without the header, so the caller read it as a broken answer.
- The build reads the durable names recorded by a method of an object constructed with the context: a helper method of a handler that takes `JobContext` in its constructor, or of a service built with it. It read only the methods handed the context as an argument, so those names were missing from the definition's manifest and a deploy reported nothing when one was removed.
- A `subtraction` calendar whose `minus` is closed for good cuts nothing. It was closed itself, where a `union` passes over such a part.
- The outbox quarantine alert is delivered again every `AlertReminderInterval` while the source holds quarantined rows. It was sent once, as a `manual` alert. It has the new kind `condition` (`AlertKind.Condition`, 50), for a state Acta watches and resolves itself; no recovery of the watching job closes such an alert.
- Every operator view lists its columns in its table's order. `calendars_view` shows the calendar's definition (`definition_text`), `jobs_view` the job's event recording level, and `schedules_view` the anchor of an interval (`interval_anchor_at_utc`).
- `jobs migrate` and `schema-pg.sql` install into a PostgreSQL schema a DBA made, by a login without the `CREATE` right on the database. `CREATE SCHEMA IF NOT EXISTS` asked for that right even where the schema existed.
- On SQL Server, a schedule bound to a calendar matches the calendar's name exactly in every calendar operation. `schedules.expression` compared names without regard to case in a database with such a collation.
- A calendar's content hash is lower-case hex, as every other stored hash is.
- A handler's alert that repeats under its deduplication key at a higher severity is sent again, with a fresh delivery budget. The open alert took the new severity and was not sent, so a warning that turned critical reached nobody before the daily reminder.
- Acta reads and writes the values of its own jobs, and a group wait's deadline, with its own JSON, whatever serializer the application registers. A custom naming policy changed the stored member names, and a Native AOT serializer with no metadata for those types failed the alert and retention jobs. The outbox summary and the parked outbox command are camelCase, as all other stored JSON is. The instants in these values are ISO 8601 UTC, named for the column each is compared with (`createdAtUtc`, `retentionUntilUtc`); they were .NET ticks, which nobody could read or write by hand.
- The event of a failed attempt names the step or the signal that failed it in its details (`step`, `signal`). A restart reads the signal from there. It read it out of the English message.
- A schedule whose expiry pauses it is not paused again by the occurrences its resume, or its timed pause's end, was to pass over: not when the job was still busy at the pause's end under `Skip`, and not when a changed calendar moved the schedule's next occurrence.
- A deploy refused because a declared schedule has no next occurrence, as under a calendar closed for good, names the schedule and its job.
- The health check does not read Degraded for a schedule that is late only because its own earlier job has not finished.
- A job whose lease is lost while its setup repeats a failing read goes back to the queue uncharged. The setup repeated the read until the worker stopped, and the job held an executor.
- A failed step is recorded when the attempt is cancelled as its body throws, as a successful one is. An at-most-once step was left `pending`, so its next execution read it as interrupted and lost the reason.
- An at-most-once step whose body ends the job with `ctx.FailAsync` or `ctx.CancelAsync` is recorded `failed` with that reason, so a restart runs it again, as it does after a body that threw. The step was left `pending`, and the restarted job failed with the step interrupted although the body had said how it ended. A body that cannot know whether its effect happened throws `OutcomeUnknownException`, and no restart runs it again.
- An outbox requeue or discard over many quarantined rows moves them in batches. One statement moved them all, and a large enough quarantine outlasted the command timeout on every pass.
- With `PrefetchSlots` set, a job claimed for an executor that is free but whose last result is still being written is not handed back unrun as prefetched.
- On SQL Server, a schema install or migration that loses a deadlock runs again. It failed the deploy.
- A Slack alert escapes its runbook link, and the transport renews its connections, so it follows a change of the endpoint's address.
- A rate limit's check for one shared rate passes over retired definitions. A retired one refused a new job on its meter, with an error that named an override that did not exist.
- `definitions_view` shows a definition's tenant requirement, lane, default input, display name and description, and lists `manifest` and `input_template_json` after `result_format_name`, where the table has them. It showed none of the first five, and the last two came last.
- On SQL Server, a lease renewal answers each execution a worker holds by its own execution number. A worker that held two attempts of one job could be told for one heartbeat that the stale one was renewed.
- With `Acta.EntityFrameworkCore`, the context's transaction refuses a rollback to a savepoint with `InvalidOperationException` once a save has written staged jobs into it. The rollback undid the jobs' rows while Acta took them as written: the commit succeeded and `StagedJob.Ref` named a job that did not exist.
- On SQL Server with `READ_COMMITTED_SNAPSHOT` off, three writes take a job's state row before its `jobs` row, as every other write does: a deploy's schedule registration and a definition override, for a recurring job's slot, and an enqueue that names parent jobs from outside a handler, which also locks the parents in id order. Each could hold the `jobs` row while it waited for the state row, and deadlock with a write that held the two the other way round; the server broke the deadlock and the write repeated or failed.

### Evidence

The engine was certified with one Acta Verify release run on PostgreSQL, SQL Server, and SQLite, on `49440938d`, reported in [`docs/reference/benchmark.md`](./reference/benchmark.md) and on [useacta.net/benchmark](https://useacta.net/benchmark). The tagged commit adds to it documentation and three commits of test fixes, named in the release record below; it changes nothing the engine or Acta Verify runs. A first run, a day earlier on an earlier commit of the candidate, found no failure and was inconclusive in one scenario: the overload it offered on PostgreSQL and SQL Server no longer grew a backlog on the faster engine, so there was nothing to recover from. The overload is now three times what the workers were seen to complete, and the whole suite ran again.
- **Result.** PASS in 4 h 28 min: every correctness, fault, and chaos scenario on every database, and every trial's ledger. Of the suite's 359 cases, 344 passed, and the other 15 do not apply to their database, each for a written reason. The verdict rests on correctness alone; the speeds below are measurements of this machine.
- **Chaos certification.** On the shipped lease timings, 1,000,000 jobs on PostgreSQL and on SQL Server with a worker killed every 5 s: 84 busy kills reclaimed on PostgreSQL and 81 on SQL Server. SQLite passed at 10,000 jobs, with 35 busy kills reclaimed.
- **Throughput.** Four PostgreSQL workers polling held 38,100/s offered for 60 s and again for 120 s, completing 38,096 fully executed, durably completed jobs per second with p99 1.4 s. One worker, woken in process, completed 19,988 a second with p99 1.1 s. SQL Server completed 17,195 a second on four workers (p99 1.0 s) and 12,100 on one (p99 1.3 s); SQLite completed 536 on one worker with p99 135 ms. Each figure but PostgreSQL's four-worker one is the highest rate held for 120 s, below a rate that held for 60 s and missed at 120.
- **Drain.** Eight workers drained a backlog of 1,000,000 jobs at 105,075 a second on PostgreSQL and 50,575 on SQL Server (the steady rate on the database clock); one SQLite worker drained 100,000 at 6,755.
- **Compared with rc.16.** Measurement version 4 replaced version 3, so `acta-verify compare` does not set the two runs side by side, and they are compared by hand. Version 4 holds each rate for 60 s instead of three 30 s passes, searches for the highest rate a headline scenario holds instead of trying written rates, keeps up to 512 enqueue calls in flight on PostgreSQL instead of 256, and no longer waits for a quiet disk before each trial; rc.16 ran on .NET 10.0.15 and this run on 10.0.16. Every drain was as fast or faster: 105,075 against 82,687 on PostgreSQL, 50,575 against 46,717 on SQL Server, 6,755 against 6,566 on SQLite. rc.16 held 15,049 a second on four PostgreSQL workers and 7,500 on one, 5,000 on SQL Server on four workers and on one, and 250 on SQLite, missing the next written rate on each. Five p99s read clearly higher than rc.16's, and SQL Server's one-job enqueue read 35 ms against 31. Each of the five was run on both releases in turn, twice, in equal 60 s windows. Four were faster on rc.17 both times: PostgreSQL's mixed payloads at 2,500/s, 58 and 53 ms against 92 and 98; 64 KB payloads at 1,000/s, 59 and 90 against 124 and 130; 4 KB payloads at 5,000/s, 47 and 48 against 78 and 77; and SQL Server's one executor at 150/s, 36 and 32 against 66 and 83. The fifth held: one SQL Server lane at a steady 100 jobs a second, where each job waits for the one before it. Over thirteen runs of each release, rc.17's p99 had a median of 53 ms against rc.16's 36 ms, inside the 2 s target. At its limit the lane completed as many jobs on rc.17 as on rc.16 (180 a second on both, then 108 against 95), and with SQL Server's commits not waiting for the disk the two matched, p99 23 and 24 ms against 21 and 24. The gap is accepted for rc.17 and checked again before 1.0.0.
- **CockroachDB and YugabyteDB.** The PostgreSQL conformance suite passed on one-node CockroachDB, 2,079 tests with 35 skipped, and on one-node YugabyteDB, 2,093 with 21 skipped. On three nodes of each, a member was stopped while its jobs ran, twice, and the surviving nodes finished the work; failure and success stamps written through different nodes kept their order in all 60 pairs. This candidate publishes no throughput for them. When the suite ran again on the test fixes, YugabyteDB passed the same 2,093, and CockroachDB passed 2,078 and failed the deadlock census: the server counted one deadlock, which it broke and replayed by itself, and no test saw an error. Which two statements met is not yet known; it is looked into before 1.0.0.
- **PostgreSQL and SQL Server versions.** The PostgreSQL conformance suite passed on 16, 17 and 19 as well as on 18, and the SQL Server suite on 2019 and 2025 as well as on 2022, with read-committed snapshot on and off; the release run and the benchmark are on PostgreSQL 18 and SQL Server 2022.
- **useacta.net.** The homepage states 38,096 fully executed, durably completed jobs per second on four PostgreSQL workers. The benchmark report is a page of the site.
- **Not done for this candidate.** The dashboard's manual accessibility pass (keyboard, a screen reader, zoom). The worker crash recovery how-to needs two worker processes, which the how-to runner does not start; the chaos runs above kill workers and reclaim their jobs.
- **Release record.** The run's bundle is `20261216T212912049Z-e18126c509f64d4c84550e36bb930b9c`, and the `result.json` line of its `checksums.sha256` is `5ba3b109c47fe9a343da14fc35c2cdcb1217b170f55d66493f91de39e0bd5ed1`. The three-node run is `20261217T031621730Z-2a79f7d1962d437f8013b40b7ea0f8e1`, and its line is `ef63754fefb3c7611ef2220378284d6c924c229bb246bdeba5559dcce4b72277`. Servers: PostgreSQL 18.6, SQL Server 2022 CU27 (16.0.4295.3), SQLite 3.54.0, CockroachDB 26.4.1, YugabyteDB 2026.1.3.1. The gates on `49440938d`: the build, the formatter, the generated-file check, the fast suite, the three conformance suites and SQL Server's with read-committed snapshot off, the EF Core suite, Verify's own tests, every other runnable how-to, the Native AOT publish, the package smoke test, and the dashboard's unit, build, size and browser smoke checks. Changed after the run, in tests only, after GitHub's checks of the first documentation commit failed in the tests' own timing: `54fa0265f` stops a unit test of the worker's claim loop racing its fake store; `b587b0661` reads two outbox lane tests' jobs by lane position where they landed on one clock stamp; and `42141f1c0` ends a stall of the SQL Server suite with read-committed snapshot off, seen on SQL Server 2025 in about half its runs, where a test that held a row on purpose stopped the other tests' scanning reads until they had taken every pooled connection. The tests that hold a row now run on schemas of their own, and with the option off the tests' own reads of the ledger run under snapshot isolation, so only the engine's statements run on locking reads. On `42141f1c0` the build, the formatter, the generated-file check, the fast suite, the three conformance suites, the EF Core suite and Verify's tests passed again, and the SQL Server suite passed with the option on and off on 2019, on 2022, and three times in a row on 2025.

## 1.0.0-rc.16

Tagged 2026-12-06. rc.16 re-cuts the baseline so that the data model can freeze. No name or key the engine stores with a job holds a numeric id, a database records which ledger it is, a step hands its body an idempotency key, an EF Core context stages a job in its own save, and PostgreSQL 16 is supported.

### What a consumer must change

**Drop and reprovision every database an earlier candidate provisioned**: the baseline is re-cut, and nothing translates the old one. A database stamped by rc.15 is refused at startup with the drop-and-provision message, and a SQLite file is deleted and started from a new one.

**Cancel a job where you purged one, and let retention delete it**: manual purge is removed, with `IJobs.PurgeAsync`, `POST /jobs/{jobRef}/purge`, the dashboard's Delete record and the `job.purged` event. A parent's cancel takes its whole non-terminal subtree, and retention deletes finished jobs at their `retention_until_utc`.

**Rename `PayloadContractDriftMode` to `ContractDriftMode`, and `PayloadContractDriftException` to `ContractDriftException`**: a rename and nothing else. Rename the configuration key too, since the binder ignores a key it does not know.

**Take the step alone in every step body and check, `step => ...`**: `ctx.RunStepAsync("charge-card", ct => ChargeAsync(order, ct), ct)` is now `ctx.RunStepAsync("charge-card", step => ChargeAsync(order, ct))`. A `RunWithLockAsync` action and a `GetOrSetVariableAsync` factory that returns a task take nothing, `() => ...`. Each uses the handler's `ct`. A body that ignored its token still compiles, its parameter now the step, so read those by hand.

**Pass `atMostOnce: true` where a step took `o => o.AtMostOnce()`**: `ctx.RunStepAsync("charge", step => bank.ChargeAsync(order, step.IdempotencyKey), o => o.AtMostOnce())` is now `ctx.RunStepAsync("charge", step => bank.ChargeAsync(order, step.IdempotencyKey), atMostOnce: true)`. `StepOptions` and `StepOptionsBuilder` are gone. The step runs as before, and the build reads its guard from the flag when it is a constant.

**Pass no token to a call on `ctx`**: delete the last `ct` argument. The compiler reports each call except `GetVariableOrDefaultAsync<object>(name, ct)`, where the token becomes the default value. A call is cancelled with the attempt, as before, and a shorter limit of your own is a wait's `timeout` or a source the body links from `ct`. `IJobs` and the other client APIs keep their `ct`.

**Pass the child, not its id, to `ctx.GetChildResultAsync<T>`**: it and `ctx.TryGetChildResultAsync<T>` take a `JobLookup`, so `GetChildResultAsync<Receipt>(charge.JobId, ct)` is now `GetChildResultAsync<Receipt>(charge)`. An id from elsewhere is `JobLookup.ById(id)`.

**Keep a map group's name within 95 characters when its keys can be hashed**: the hash in a map child's name is 32 hex digits where it was 16, and `MapAsync` throws `ArgumentException` for a longer group name whose key needs the hash.

**Match the new stored names in SQL of your own**: no name or key the engine stores with a job holds a numeric id. A child's latch is `sys.child.` and the child's ref as 32 hex digits, a scheduled occurrence's key is `sys.occurrence.{hash}.{ticks}`, a manual trigger's is `sys.manual.{firing}`, and an automatic alert's is `auto:job_{uuid}:{kind}:{reason}`. [Architecture decisions](./architecture-decisions.md#storage-and-naming) state every form.

**Spell a name in lowercase in SQL of your own on SQL Server**: a name is stored lowercase and its column is now compared bytewise, so a query or an `enqueue_job` call that wrote `Billing` for `billing`, which a case-insensitive database matched, no longer finds it. PostgreSQL already compared that way.

**Read a lock by its columns where SQL of your own parsed the packed `lock_key`**: a row is keyed by `namespace_id`, `lock_kind_code` (`lock`, `concurrency`, `rate` or `turn`), `lock_key` and `slot`, and `lock_key` now holds the caller's key alone: the `RunWithLockAsync` key, the concurrency key, or the rate name. A concurrency slot's number is its `slot`, a rate meter's start state is `next_start_at_utc`, and a job waiting for its rate turn has a `turn` row whose `slot` is the job's id.

**Read a park's message from the job's event**: `job.execution-yielded` no longer carries a message. The event written with it (`job.rescheduled`, `job.slept`, `job.suspended`, `job.paused` or `job.cancelled`) carries it as before, so the sentence is stored once, and the yield keeps its duration, worker, outcome and reason. A wait that finds its signal already raised writes the yield alone.

**Expect a rate limit to cap starts**: at most the burst start at once and at most `R*T+B` in any `T` seconds, `B` being one second's worth of the rate and at least one, where a turn honoured late could start beside an on-time one. A meter of one per second or slower is strict, burst 1: no two starts closer than its interval. A due turn stays due until it starts, so a job picked up late keeps its turn, and jobs due at the same moment start in the order they ask.

**Declare the namespace on the assembly, and call `AddWorker<T>()` where you called `Run<T>("ns")`**: add `[assembly: JobNamespace("shipping")]` once in the project, with the name you passed to `Run`, and `j.Run<ShippingJobs>("shipping")` becomes `j.AddWorker<ShippingJobs>()`. The owner team and the description move into the callback beside the alert channels and the outbox relay, `j.AddWorker<ShippingJobs>(w => w.OwnerTeam = "payments")`, and `w.AddManifest<T>()` is gone: a worker runs its one manifest. The generated manifest takes the declared namespace's name, so a project `Web` that declares `"shipping"` has `ShippingJobs` where it had `WebJobs`. A project with jobs and no namespace line fails the build with `ACTA0154`, which names the line to add; give it the name you passed to `Run`, because the stored jobs are under that name. A `Run<T>(name)` whose name was computed at run time, such as a namespace per test, becomes `j.OverrideNamespace<ShippingJobs>(name)` beside `j.AddWorker<ShippingJobs>()`.

**Delete `Reference<T>("ns")`**: a generated call carries its namespace and job name, so a process that only enqueues registers nothing, and `UseActaOutbox()` takes no `Reference` either. A contract built by hand, `new JobContract<ShipOrder>(typeof(ShippingJobs), "ship-order")`, is now `new JobContract("shipping", "ship-order", JobPayloadFormat.Json)`. In a process that runs no worker, enqueue with the generated call rather than a bare input: the input finds its job only once the assembly that declares the job has loaded.

**Delete any use of `Acta.ActaJobs`**: the framework's own manifest and its `SysAlerts()`, `SysOutbox()` and `SysRetention()` calls are no longer public. The engine starts the system jobs in every worker's namespace, and an application never enqueues them.

**Expect `--force` to deploy what `Fail` refuses**: `jobs deploy --force` and `jobs migrate --force` also deploy contract drift under `ContractDriftMode.Fail`, for that one deploy. A refused deploy exits 1 after it prints what changed, and `--json` carries it as `refused`.

**Read the ledger first in what `jobs deploy` and `jobs migrate` print**: the first line is `ledger eu` or `ledger (no name)`, and under `--json` the first key is `ledger`.

**Expect the CLI to read `<job ref>@<text>` as an address**: it was an idempotency key. A text after `@` that is not a ledger name, or a ledger the database does not answer to, exits 64.

**Expect a job tree to be kept until its root is finished and due**: a finished job is kept until the tree's root has finished and the root's own retention is due, where only its direct parent was read.

**Write `jobRef.Value` where a `JobRef` stood in for a `Guid`**: the implicit conversion is gone, and the compiler finds every use. The conversions to a `JobLookup` stay.

**Delete `EnableNumericIdLookup` from your endpoint options**: the HTTP API and the dashboard no longer take a job's numeric id. The CLI keeps `id:<n>` on its reads.

**Query a log by `ActaJobRef` where a message named a job by `ActaJobId`**: the messages written outside an attempt's log scope name the job by its ref. The scope still carries both fields on every line written while the attempt runs.

**Read an event's `eventId` and `entityId` as strings over HTTP**: they are strings of digits, since a 64-bit id passes what a JavaScript number holds, and the `entityId` filter takes the same digits. In .NET both stay `long`.

**Read a problem's `reasonCode` as `ProblemReasonCode` in a client generated from the OpenAPI document**: it was `EnqueueRejectionReason`, and it gains `ledger-mismatch`, `ledger-required` and `ledger-unreachable`. Regenerate the client.

**Send `X-Acta-Ledger` to a ledger that has a name**: a host whose ledger is named answers a request under `/v1` only when the header names a ledger, and answers 400 with `reasonCode` `ledger-required` without it. `GET /ledgers` and `GET /capabilities` take none, and capabilities answers the name. A ledger with no name takes no header, as before, and refuses one. The confirmation header cannot be named `X-Acta-Ledger` or `X-Acta-Forwarded`.

**Read `IJobs.Provider` as nullable**: it is `DbProvider?`, null on a hub, a host that selects no provider. A host with a provider answers as before.

**Name the `JobContext` argument `ctx:`** where a call to `IJobPipelineBehavior.InvokeAsync` or a `JobHandlerInvokeDelegate` named it `context:`.

**Run a relocated PostgreSQL script only while no application migrates that schema**: the published script's installer lock is a number computed for the schema it was generated for, so a copy with the schema name replaced still excludes another run of itself, and no longer a migration of the schema it names. The script's header says so.

**Match an oversized request by its status, 413, not by its title**: enqueue job, update job input and raise job signal answered with titles of their own, `Input too large.` and `Signal value too large.`. Every route now answers `Request body too large.`, the title the OpenAPI document already gave for all of them. The status and the detail are unchanged.

**Catch `JobControlException`, or `HandlerFailException`, `HandlerCancelException` and `HandlerPauseException` by name, where a catch named `HandlerControlException`**: the abstract class between them is gone, and the three derive from `JobControlException` directly.

**Take `IJobs` where you injected `IActaOperations` or one of its groups**: `IActaOperations` is gone, and the container resolves `IJobs` alone, not `ISchedules`, `ICalendars`, `IDefinitions`, `IWorkers`, `IAlerts`, `ITenants`, `INamespaces`, `ITags`, `IOutbox` or `ILedger`. Each is a property of `IJobs`, as `Provider` is, so `acta.Schedules.PauseAsync(schedule)` is now `jobs.Schedules.PauseAsync(schedule)`, and a constructor that took `ISchedules schedules` takes `IJobs jobs` and calls `jobs.Schedules`.

**Call `jobs.ListAsync` where you called `ILedger.ListJobsAsync`**: `acta.Ledger.ListJobsAsync(query, ct)` is now `jobs.ListAsync(query, ct)`, with the same query, page and errors.

**Read `host.Jobs` where a test read `IActaTestHost.Operations`**: `host.Operations.Schedules.TriggerAsync(lookup)` is now `host.Jobs.Schedules.TriggerAsync(lookup)`.

**Name the operator with `jobs.As(...)` where a control verb took `actor:`**: `jobs.CancelAsync(job, "Duplicate order", "alice")` is now `jobs.As("alice").CancelAsync(job, "Duplicate order")`. No verb of `IJobs`, of its groups or of `JobHandle` takes an `actor`, and the compiler reports each call that named one. `As` answers the same operations acting as that operator: every verb called on the answer, on its groups (`jobs.As("alice").Schedules.PauseAsync(schedule)`) and on a handle it gives out records the name, and `jobs` itself records none. The two `RaiseSignalAsync` overloads that put the token fourth are gone, since the token is fourth now. The HTTP API, which takes the actor from the authenticated caller, and the CLI's `--actor` are unchanged. A double or a decorator of `IJobs` gains `As` too: a test double that asserts no operator answers `this`, and a decorator answers an object that keeps what it adds, because the HTTP routes and the CLI call their control verbs on the answer.

**Add `For` to a double or a decorator of `IJobs`**: `IJobs` gained `IJobs For(string ledgerName)`. A test double throws `ArgumentException`, as a host with no peer does, and a decorator answers an object that wraps the inner `For(ledgerName)`.

**Add `ListAsync` to a double of `ILedger`**: `ILedger` gained `Task<ListLedgersResponse> ListAsync(ListLedgersQuery query, CancellationToken ct = default)`. A double answers one item for its own ledger: `new ListLedgersResponse([new(ledgerName, IsHome: true, ApiUrl: null)], null, false, 50, null)`.

**Give the request's identity an authentication type if the HTTP API should record its name**: the API records an operator only for an identity a handler authenticated (`IsAuthenticated`). A name on a bare `ClaimsIdentity` was recorded before and is not now.

**Expect two `JobHandle`s of one type on one job to be equal**: equality is by the job, whichever call answered the handle, whoever its operator is and whether its ref is bare or addressed, so a handle keys a dictionary. A handle from `jobs.As("alice")` and one from `jobs` differed before.

**Declare `Task<JobHandle>` where a method hands on the raw enqueue as a `Task<EnqueueJobResponse>`**: `jobs.EnqueueAsync(request)` answers the `JobHandle` a typed enqueue answers. `EnqueueJobResponse response = await jobs.EnqueueAsync(request)` compiles unchanged, but `Task<EnqueueJobResponse> EnqueueAsync() => jobs.EnqueueAsync(request)` does not, since a task of the handle is not a task of the response.

**Write `Retention = TimeSpan.FromDays(365)` to keep a year**: the default of `JobsOptions.Retention` is 90 days, where it was 365. It is the retention of every job whose `[Job]` states no `JobRetention`, which a deploy writes to the definition as `retention_seconds` (`retention_seconds_effective` reads it unless an operator override stands); how long Acta keeps every event, every alert and every terminal worker row; and how long such a job holds its idempotency key, since retention deleting the job frees the key. A job keeps the date it landed with, so the new default applies to jobs that finish after the deploy that writes it. A host that wants a year sets `options.Retention = TimeSpan.FromDays(365)`.

### Additions

- PostgreSQL 16 is supported. CI runs the conformance suite on 16, 17, 18 and 19.
- Single enqueues share a write under load. A process has sixteen `IJobs.EnqueueAsync` calls in flight to a ledger at once; a call that finds them all busy waits, and the first to finish writes the waiting jobs, up to 128, in one statement and one commit. A job with an idempotency key or an input over 32 KiB, an enqueue in your own transaction, and a child a handler starts are each written alone, as before. A call cancelled while its job waits stores nothing, and a cancel that arrives once a shared write holds the job is ignored: the call returns the stored job ([transaction and retry ownership](./sql-internals.md#transaction-and-retry-ownership)).
- A PostgreSQL batch enqueue runs only the statements its jobs need: one with no child and no named tenant skips the parent and tenant checks, and an enqueue with no tags runs no statement for them.
- An outbox relay batch the ledger refuses is halved until the refused record is found, and every half without one is delivered whole. One refused record in a batch of a thousand, a suspended tenant's for one, costs about twenty enqueue calls where it cost a call for each record; a batch refused record by record costs about twice what it did.
- `Acta.Postgres` (`UsePostgres`) now runs on CockroachDB and YugabyteDB with automatic server detection and no separate registration. Verified locally with the PostgreSQL conformance suite on one node (named-argument `=>` direct-SQL recipes skipped on CockroachDB in favor of positional direct-SQL tests) and 3-node cluster member-stop failover and cross-node stamp checks in Acta Verify; release chaos validation and the published benchmark stay on PostgreSQL, SQL Server, and SQLite ([compatibility and support](./compatibility-and-support.md)).
- On CockroachDB, `Acta.Postgres` verifies effective `transaction_isolation = 'read committed'` once per session on first open and during migration and startup preflight, failing fast on `SERIALIZABLE` (under which CockroachDB ignores `FOR SHARE` execution fences and refuses laned enqueues). An external outbox source on CockroachDB may remain `SERIALIZABLE`.
- Acta's PostgreSQL SQL creates no temp table, so the workers' login needs no `TEMPORARY` privilege on the database.
- On PostgreSQL, `DeadlockRetryAttempts` also replays an operation the server aborted with a serialization failure, `40001`, as it replays a deadlock victim. A caller's own transaction still gets one attempt.
- `JobsOptions.Retention` takes any whole number of hours from 1 hour to 24,855 days, where it took whole days from 1 to 3,650.
- `Acta.EntityFrameworkCore` stages a job on an EF Core context. Add `.UseActa()` to the context's options, call `db.Enqueue(...)` beside the entities, and `SaveChangesAsync` writes the job in the save's own transaction. With `.UseActaOutbox()` instead, the same calls write an external outbox row for a relay to carry, with no Acta container. `StagedJob.Ref` names the job after the save. It needs EF Core 10 or later. The developer guide has the rules, and how-to 030 runs it.
- `IActaBuilder.OverrideNamespace<TManifest>(name)` runs a manifest's jobs under another namespace in one container: its worker runs there, and its generated calls and inputs enqueue there, whichever of the two lines comes first. Every container that enqueues to those jobs states the same override, and `IActaOutboxBuilder.OverrideNamespace<TManifest>(name)` does it for an EF Core outbox context. A container overrides a manifest once. Tests that share a schema use it to give each host a namespace of its own.
- The provider call takes the connection string: `acta.UsePostgres(connectionString)`, `UseSqlServer(connectionString)` and `UseSqlite(connectionString)`, each with the options callback optional after it. The callback form stays.
- A handler that takes `JobContext` may leave `CancellationToken` out: `Task Handle(TIn input, JobContext ctx)` is a valid shape.
- One project can hold several namespaces. `[JobNamespace("cards")]` on a class puts its jobs, and its nested classes', in `cards`, with a generated manifest of their own, `CardsJobs`, that `j.AddWorker<CardsJobs>()` runs. A job name is unique within its namespace. A class that declares none takes the assembly's namespace, and with no assembly line the build fails with `ACTA0155` at each such class.
- A step hands its body an idempotency key. `step.IdempotencyKey` stays the same for as long as the step's row does, across a retry, a crash and a restart, and `step.IdempotencyKeyFor("refund")` gives each of several effects in one body a key of its own. The developer guide shows its use and its limits, and how-to 225 runs it.
- The build reads a job's durable names. A generator collects the step, signal, timer, variable and child names a handler records and writes them in the job's descriptor.
- A definition stores its durable names, and `jobs deploy` reports the ones a build removed: logged under `Warn`, refused under `Fail`.
- A definition stores its input template, so `IDefinitions.GetInputTemplateAsync` and `GET /definitions/{jobNamespace}/{jobName}/input-template` answer on a host without the job's code. They answer what a deploy stored, so a job no deploy has written reads as not found where a host that declared it answered from its own build. `definitions_view` shows it as `input_template_json`.
- `jobs deploy --dry-run` runs the real deploy, prints its report and rolls it back.
- Concurrency tokens are 64-bit: the `version` column of every table that carries one is `bigint`.
- A step records the execution that started it and the one that recorded its outcome, and a checkpoint the execution that wrote it. `ListJobStepsItem` gained `StartedExecutionNumber`, `RecordedExecutionNumber` and `IdempotencyKey`, and `ListJobCheckpointsItem` gained `ExecutionNumber`, so code that builds one positionally names its arguments.
- The `migrations` table records a content hash for a migration the runner applied. A null means the script was applied by hand.
- No rule reads the order of an id: a lane runs its members in position order (`jobs_state.lane_position`, `jobs_view.lane_position`), the alert projector compares execution numbers (`alerts.last_projected_execution_number`), and alert delivery sends the oldest due alert first. An id promises identity only.
- Retiring a definition cancels its parked jobs in passes of at most 1,000, each its own transaction, before the call returns, so a definition with a million jobs is never one transaction. A retire a crash cut short is finished by retiring the definition again.
- An event names its subject by its public identity. `ListEventsItem.Subject` is a ref, a name or a `{jobNamespace}/{name}` path, and null once the row is gone. It stands after `EntityId`, so code that builds the item positionally names its arguments.
- A database knows which ledger it is. Its first committed deploy, from a host that runs a worker or from one that runs none, adds its row to the `ledgers` table with an optional name, and `GET /capabilities` answers it as `ledger`. The deploy that names a ledger logs one warning that the name is permanent. The operator guide shows how a ledger is named.
- A ledger's name is up to 16 lowercase letters, digits and inner hyphens, starting with a letter, such as `eu-west-1`.
- A host may configure the ledger's display name and description beside its name: `DisplayName` and `Description` on the provider options. Each deploy writes a configured value to the `ledgers` row over what it has, and one left unset leaves the row's.
- A host reaches another application's ledger as a peer: `j.AddLedger("analytics", l => l.UsePostgres(connectionString))` registers it and `jobs.For("analytics")` answers the whole of `IJobs` on it, the operator of `jobs.As(...)` kept. The name is the peer ledger's name, and the first call that connects refuses a schema this build cannot read and a ledger that does not answer to the name. The host never migrates a peer, deploys to it or runs a worker on it. A ref it hands out is addressed to the peer by its ledger's name, an enqueue through it wakes no worker (the peer's workers find the job at their next poll), and the CLI stays on the host's own ledger; the HTTP API and the dashboard reach another ledger through a `UseApi` line alone.
- `jobs.Ledger.ListAsync(new ListLedgersQuery())` lists the ledgers a host reaches: its own first, then its `AddLedger` lines by name. A line may give the ledger's API with `l.UseApi("https://us.internal/acta/api")`, alone or beside a provider, and the list answers it as `ApiUrl`. A host with a `UseApi` line sets its own `LedgerName`, and no line carries that name; a host that breaks either rule does not start.
- One host's HTTP API answers for several ledgers. A request names its ledger in the `X-Acta-Ledger` header: the host answers for its own, and sends a request for a ledger a `UseApi` line names on to that ledger's API, after its own permission, controls and confirmation checks, with the caller's `Authorization` header, and answers with that ledger's answer marked `X-Acta-Ledger`. `GET /ledgers` lists the ledgers a host answers for, only those the caller may read where `RequirePermissions` is on. A ledger the host cannot reach answers 502 with `reasonCode` `ledger-unreachable`. `ConfigureLedgerRequest` on the endpoint options sets the credential sent on where the caller's own header is not what the other ledger takes.
- `AddActaScopePolicies()` on `AuthorizationOptions` defines the four permission policies from the scopes in a caller's token: `acta.read` holds read on every ledger a host answers for, and `acta.eu.read` on the ledger named `eu` alone. `acta.admin` covers control, enqueue and read, and control and enqueue each cover read. Scopes are read from the `scope`, `scp` and `roles` claims.
- A host with no database of its own, a hub: `UseActa` with no provider and `AddLedger` lines that each give `UseApi`. With `MapActa` it serves the dashboard and the API over the ledgers it lists, requires `X-Acta-Ledger` as a named ledger does, and runs no worker. In C# `jobs.Provider` is null, `jobs.Ledger.ListAsync` answers the lines, and any other call on its own ledger throws the new `LedgerRequiredException`. A line with a provider or an `AddWorker` on such a host stops it at `UseActa`.
- From 1.0.0 the HTTP API under `/v1` only grows: a release adds routes, fields, query parameters and codes, and neither removes one nor changes what one means.
- On SQL Server every name column (namespace, definition, schedule, calendar, lane, rate, channel, tenant, tag, step, checkpoint and ledger names) is `COLLATE Latin1_General_100_BIN2_UTF8`, as the key columns are, so two names are equal only when their bytes are, whatever the database's collation. Under some collations, Hungarian among them, two different names compared equal. A query of your own that compares a name column with a column under another collation states the collation. The name columns of an outbox table that `CreateOutboxScript()` creates carry it too, and an outbox table created earlier keeps working as it is.
- On a named ledger every metric but `acta.completions.unsettled` carries a `ledger` tag and every line of an attempt an `ActaLedger` field, each the ledger's name. An unnamed ledger adds neither.
- On a named ledger every ref Acta hands out is an address, `job_...@eu`, and every ref Acta stores stays bare. Store and compare `Bare`, and build a lock key or an idempotency key from it. A ref addressed to another ledger is refused: `LedgerMismatchException` in C#, a 400 with `reasonCode` `ledger-mismatch`, and CLI exit 64.
- The dashboard reads both forms of a ref. A link addressed to another ledger the host lists opens on that ledger, and one addressed to a ledger it does not list opens on the refusal's sentence.
- On a host that lists more than one ledger the dashboard opens on Global overview: every ledger's state and counts in one table, the ones with trouble first, each asked from the browser through the host. A list of ledgers above the namespace list moves the page to another one, an address names its ledger as `ledger` beside `ns`, and a ref addressed to another listed ledger opens there. A ledger that does not answer, or does not accept the sign-in, says so on its own row and screens, and the others stay usable. A host that lists one ledger looks as before.
- The dashboard's payload Download reads the payload and saves it as a file, where it was a plain link, so that it works for a ledger the host reaches by its API.
- The job page places each step under the execution that began it, and a step's name opens its idempotency key.
- A how-to page ends with a link to its program's complete source on GitHub, where it embedded the whole program.
- A tenant registration says whether it created the tenant. `RegisterTenantResponse.Action`, and `action` in the body of `POST /tenants`, is `applied` for a tenant the call created and `already-in-state` for one that was there; the status is 200 for both. Code that builds a `RegisterTenantResponse` passes the third argument.
- A worker stores when its lease window ends: `workers.expires_at_utc`, and `acta.workers_view.expires_at_utc`, set one lease ahead at each heartbeat by the worker's own options. The workers list's `stale` and the overview's stale count and executor capacity read that instant, where each read the last heartbeat against the reading host's own lease, so hosts with different heartbeats on one ledger read one answer. The dead-worker pass counts from it too and adds its own host's margin, so it never marks a worker Dead while that worker's lease runs.
- A worker's read says whether it is stale. `GetWorkerResponse.Stale`, and `stale` in the body of `GET /workers/{workerRef}`, is judged as the workers list judges it, and the dashboard's worker page reads a stale worker as stale, where it read "Active and healthy". Code that builds a `GetWorkerResponse` by position passes `Stale` before `StartedAtUtc`.

### Fixes

- Crash recovery reclaims expired leases a hundred at a time, each batch in a transaction of its own, and a pass walks them all; a job another transaction holds waits for the next pass and holds up none behind it. One transaction took every expired lease in the namespace: after a crash that left thousands on a slow or loaded database it could outrun the command timeout and roll back, pass after pass, with nothing reclaimed.
- A step whose body returned, or a variable whose factory returned, is recorded even if a timeout or a shutdown cancelled its attempt meanwhile.
- A calendar definition names each problem once: an excluded range with `toUtc` and no `fromUtc` reports `fromUtc: required.` where it reported a format problem, and only an empty list is told to list at least one item: an `instants` list whose items do not read, or an `instants`, `of`, `times` or weekday value that is not a list, no longer also reports `list at least one instant.`, `operand.`, `time.` or `weekday.`
- On SQLite, an engine older than the supported one is refused before the database file's journal mode changes, so a refused file is left as it was.
- Stored JSON keeps text as written. A payload Acta serializes (an input, a result, a step's result, a variable, a signal's value, a calendar's definition, an outbox row's tags) is compact JSON with only the escapes JSON requires: `Vončina's` where it stored `Von\u010Dina\u0027s`. The `Encoder` and `WriteIndented` of your own options no longer reach stored bytes, so two writers that differ only in escaping or indentation raise the same value.
- A schedule's `TimeZoneId` that holds a character outside ASCII is refused at startup, on an interval too, which reads no zone and so took any text.
- On SQL Server, `jobs_view`, `steps_view`, `checkpoints_view` and `events_view` read stored JSON as UTF-8. In a database whose collation is not a UTF-8 one, `input_text`, `result_text`, `value_text` and `details_text` garbled every character outside ASCII.
- On PostgreSQL and SQL Server, a job list filtered by `CorrelationKey` seeks a new index, `ix_jobs_correlation_key`, and reads only the jobs that carry the key. It read the whole `jobs` table to find them, however few there were.

### Evidence

The engine was certified with the Acta Verify release suite on PostgreSQL, SQL Server, and SQLite, reported in [`docs/reference/benchmark.md`](./reference/benchmark.md) and on [useacta.net/benchmark](https://useacta.net/benchmark). Two runs make the record. The release run on `697889a3e`, the release branch before its commits were squashed, whose tree is the tree of `605d5aeae`, passed on PostgreSQL and SQLite and stopped short on SQL Server: two of Verify's ledger checks compared text in two collations, which SQL Server refuses, so every SQL Server case was left incomplete and none failed. The fix, `3e3508502`, changes only Verify and its test, and SQL Server was run again whole on that commit. Changed after the runs: the dashboard's layout in fonts wider than Windows' (the Overview's time column and a phone's lineage line) and its tests, CI configuration, which runs the dashboard smoke on Linux and on Windows, Verify's publish, which takes a database's whole rerun as its results, and documentation. The engine, the schema, and the providers are the ones measured, and the full gates passed on the tagged tree.
- **Result.** Every correctness, fault, and chaos scenario passed on every database, every trial's ledger passed the certification checks, and every performance floor held. The report's verdict is PASS after reruns: SQL Server's results are its rerun's.
- **Chaos certification.** On the shipped lease timings, 1,000,000 jobs on PostgreSQL and on SQL Server with a worker killed every 5 s: 84 busy kills reclaimed on PostgreSQL and 82 on SQL Server. SQLite passed at 10,000 jobs, with 50 busy kills reclaimed.
- **Throughput.** Four PostgreSQL workers polling held 15,000/s offered in three 30 s passes and in the 120 s confirmation, completing 15,049 fully executed, durably completed jobs per second with p99 1.1 s. One worker, woken in process, completed 7,500 a second with p99 52 ms. SQL Server held 5,000 a second on four workers (4,991, p99 936 ms) and on one (5,003, p99 877 ms). SQLite held 250 on one worker, with p99 113 ms. Both PostgreSQL sixteen-worker ladders held every written rate up to 15,000/s: 15,314 a second on two namespaces with p99 714 ms, and 15,213 on one with p99 882 ms.
- **Drain.** Eight workers drained a backlog of 1,000,000 jobs at 82,687 a second on PostgreSQL and 46,717 on SQL Server (the steady rate on the database clock, median of three passes); one SQLite worker drained its backlog at 6,566.
- **Compared with rc.15.** `acta-verify compare` sets each run beside rc.15's. All 227 scenario runs they share passed both times, and of the 94 measured cells 28 read faster, 47 the same, and 19 slower, from one run each. Sixteen of the nineteen are p99s at rates both runs held, inside their floors. The widest, PostgreSQL's hot lane at 373 ms against 90 ms, was run alone on fresh containers: rc.15 held 120/s with p99 67 ms and rc.16 held 180/s with p99 28 ms. Three are rates, and each was run on both releases in turn, twice: PostgreSQL's four-worker drain read 35,686 and 46,727 a second on rc.15 and 42,055 and 44,983 on rc.16; SQLite's one-worker drain read 6,089 and 7,311 on rc.15 and 7,501 and 7,513 on rc.16; SQL Server's hot lane held 200/s on rc.15 and missed it on rc.16 in the first pair, and the other way round in the second. No gap held up.
- **CockroachDB and YugabyteDB.** The PostgreSQL conformance suite passed on one-node CockroachDB, 1,984 tests with 27 skipped, and on one-node YugabyteDB, 1,998 with 13 skipped. This candidate publishes no throughput for them.
- **PostgreSQL versions.** The PostgreSQL conformance suite passed on 16, 17 and 19 as well as on 18; the release run and the benchmark are on 18.
- **useacta.net.** The homepage states 15,049 fully executed, durably completed jobs per second on four PostgreSQL workers. The benchmark report is a page of the site.
- **Release record.** The run's bundle is `20261205T210827179Z-f1ac7067ee894455a715b8cefed8fafe`, and the `result.json` line of its `checksums.sha256` is `b8e8688d914e846ce4c600f05a13ff5d2985235e39ec32b7af51f50405695d05`. SQL Server's rerun is `20261206T070534957Z-696a484f6b254067bd7acaaa9de19bbc`, and its line is `6c563c1531d9cdee88b837f40b6f4b766c623bbe56a3ebeb5b2948e07ff1397d`. The gates on the tagged tree: the build, the formatter, the generated-file check, the fast suite, the three conformance suites, Verify's own tests, every runnable how-to, the Native AOT publish, the package smoke test, and the dashboard's unit, build, size and smoke checks.

## 1.0.0-rc.15

Tagged 2026-11-22. rc.15 answers an outside first-impression review before the 1.0.0 freeze, and re-cuts the baseline once more to do it. A finished handler's result is never thrown away, a step can ask the outside world before it repeats, a host declares the exceptions that are never retried, retention is one setting, a job's deduplication key is its idempotency key, SQLite's tables carry a prefix, and an execution records how long it waited to be claimed.

### What a consumer must change

**Drop and reprovision every database an earlier candidate provisioned**: the baseline is re-cut. On PostgreSQL and SQL Server `events` gains the column `wait_ms`, `jobs.deduplication_key` is `idempotency_key`, the routine `purge_expired_data` is gone, and the step-start and completion routines change (all below). On SQLite every table, index and view takes a prefix (next). A database stamped by rc.14 is refused at startup with the drop-and-provision message.

**Rename a job's deduplication key to its idempotency key**: the key a caller gives a job on enqueue, which makes a second enqueue answer the first job and is how the rest of a system finds it, is the job's idempotency key. In C#: `o.IdempotencyKey(id)` on an enqueue, `EnqueueJobRequest.IdempotencyKey`, `JobLookup.ByIdempotencyKey(namespace, key)`, `JobLookupKind.IdempotencyKey`, the helpers `IdempotencyKey.ForDefinition`, `PerHour`, `PerDay` and the rest (the class was `DeduplicationKey`), the `IdempotencyKey` member on `GetJobResponse`, `ListJobsItem` and `ListQuarantinedOutboxItem`, and `DuplicateIdempotencyKeyInBatchException`. Over HTTP the field is `idempotencyKey` and the lookup route is `/jobs/by-idempotency-key`; the CLI takes and prints `idempotency-key`. In the database the column is `jobs.idempotency_key`, with the indexes `ux_jobs_idempotency_key_root` and `ux_jobs_idempotency_key_child`, and `jobs_view` shows it under that name. A producer's outbox table names its column `idempotency_key` too, so recreate it as the outbox entry below says. An alert's key is still its deduplication key, and the outcome of a repeated enqueue is still `Deduplicated`.

**Rename `JobRequestBuilder.Deduplicate(businessKey)` to `IdempotencyKeyFor(businessKey)`**: the method keeps its parameter and its behaviour, composing `<job-name>:<business-key>` and setting it as the job's idempotency key. `IdempotencyKey(key)` beside it still takes a key already composed.

**On SQLite, read Acta's tables under the `acta_` prefix, and delete a file an earlier candidate provisioned**: SQLite has no schemas, so Acta's tables sat unprefixed in the application's file, where `jobs` or `migrations` could collide with the application's own. The schema name is now a prefix on every table, index and view Acta creates there: `acta_jobs`, `acta_migrations`, `acta_jobs_view`. Change SQL of your own that reads the file, such as `SELECT * FROM acta_jobs_view`. `Schema` is no longer refused on SQLite: the default is `acta`, another value is another prefix, and a name beginning `sqlite` is refused. A host that wrote `Schema = "main"`, the only value an earlier candidate took, removes the setting, or its tables are named `main_jobs`. `SqliteMigrations.ApplyAsync` takes the schema as its second parameter, `ApplyAsync(connectionString, schema, cancellationToken)`, so pass the token by name. A producer's outbox table keeps its name, `acta_outbox` by default.

A file an earlier candidate provisioned is refused at startup and by the published script, and nothing is created beside the old tables. Delete the file and start from a new one.

**Recreate a producer's outbox table, and name its rows by `jobRefs`**: the table's uuid column `outbox_id` is `job_ref`, and its names follow: the constraint `uq_{table}_outbox_id` is `uq_{table}_job_ref`, and on SQLite the check `ck_{table}_outbox_id_uuid` is `ck_{table}_job_ref_uuid` and the index `ux_{table}_outbox_id` is `ux_{table}_job_ref`. Drain the outbox, drop the table and create it again from the provider's `CreateOutboxScript`: `ApplyOutboxAsync` leaves an existing table as it is, and the relay fails on a table that still has the old column. Change any SQL of your own that reads the table. `IOutbox.RequeueAsync` and `DiscardAsync` take `jobRefs`, a list of `JobRef`, where they took `outboxIds`; the bodies of `POST /outbox/{jobNamespace}/requeue` and `/discard` take `jobRefs`, each a `job_...` handle, and a quarantined row in the listing states `jobRef` where it stated `outboxId`. A cursor an earlier candidate issued for that listing is refused. The recreated table also names its key column `idempotency_key`, and takes a row without one: the column is nullable.

**Rename `JobsOptions.JobEventsRetention` to `Retention`**: the option keeps its meaning and its 365-day default. A host that binds `JobsOptions` from its own configuration renames the key too: the binder ignores a key it does not know, so an old `JobEventsRetention` value would stop applying without an error and the default would take its place.

**Expect retention to wait for the alert projector, and stop calling `purge_expired_data`**: the hourly `sys.retention` job deletes a finished job or an event only once the namespace's alert projector (`sys.alerts`) has read past it, so a failure can never be deleted before its alert is raised. The projector runs a minute or two behind, which a year's retention never notices. A projector stuck on one event it cannot read delays all deletion of jobs and events in its namespace until it is cleared; the operator guide says how to see and clear it. Retention is plain SQL the worker sends: the installed routine `purge_expired_data` is removed on PostgreSQL and SQL Server, so SQL of your own that called it calls nothing now. A finished child is still kept until its parent has finished and is due.

**Delete `AlertRetention` and `WorkerRetention` from your options**: both are gone, and `Retention` is how long Acta keeps events, alerts and worker rows alike. A settled or undelivered alert is kept for a year by default, where it was kept 90 days; set `Retention` to keep less. A stopped or dead worker row is kept for the same window, which changes nothing for a host on the defaults, since a worker row already outlasted the events that name it. A value bound from configuration under either old key now does nothing.

**Expect a job that states no `JobRetention` to be kept for `Retention`, a year by default**: Acta keeps finished work and its history for a year; change it in one place, and a job that should go sooner or stay longer says so. A finished job was kept 90 days, a number no host could change; the deploy now writes `JobsOptions.Retention` to every definition that states no `JobRetention`, Acta's own `sys.` jobs included, and the worker stamps what the definition holds. Set `Retention` lower to keep less, or state `JobRetention` on the jobs that should go sooner. A changed `Retention` reaches the definitions at the next deploy, which lists each one that states no `JobRetention` under `changed`, and a job that already finished keeps the date it landed with. Applications that deploy one namespace set the same `Retention`, or each deploy rewrites the definitions the other wrote. `JobRetention = "never"` keeps a job 2,147,483,647 seconds, about 68 years, the largest value the column holds: a definition states that number over HTTP and in `definitions_view`, and the dashboard reads it as "never". The word is refused for any other duration (ACTA0105).

**Watch the log where a handler or a step returns a result over `MaxInlinePayloadBytes`**: rc.14 failed that job for good, and rc.15 stores the result. The body has already run, so the cap now only warns: the worker logs `A result of job (...) is past MaxInlinePayloadBytes`, naming the job, the step where there is one, the size and the cap. The result ceiling is 16 MiB, or the cap where a host set it higher; a result past it fails the job for good as before, with a message that names the ceiling. Everything a caller sends (an input, a variable, progress, a signal value, an HTTP body) is refused past the cap as before. A step that caught `StepFailedException` for a result between the cap and the ceiling no longer sees one.

**Read a checkpoint's value with `GetCheckpointValueAsync`**: `ListJobCheckpointsItem.Value` is gone. A checkpoint in the list states `ValueFormatId` and `ValueByteLength`, and `await jobs.GetCheckpointValueAsync(jobRef, kind, name, ct)` reads one value as stored, null when the checkpoint holds none. Over HTTP an item's `value` envelope gives way to `valueFormatId` and `valueByteLength`, and `GET /jobs/{jobRef}/checkpoints/{checkpointKind}/{checkpointName}/value` serves one value whole as the body. A page of fifty checkpoints no longer carries fifty payloads.

**Read a job's input and result from their own routes**: `GET /jobs/{jobRef}/detail` no longer carries `input` and `result`. The `job` inside it, like `GET /jobs/{jobRef}` and `IJobs.GetAsync`, states `inputFormatId`, `inputByteLength`, `resultFormatId` and `resultByteLength`; `GET /jobs/{jobRef}/input` and `/result` serve the bodies, as before. The `StoredJobPayload` schema, with its `truncated` and `byteLength` members, is gone from the OpenAPI document. Code that constructs a `GetJobResponse`, a test double for one, passes the three new members after `InputFormatId`.

**Expect a success where a handler or a step returned null**: null stores nothing. A handler that returns `null` from a declared result type now succeeds with no result, where it failed the job for good, and a step whose body returns `null` is recorded as succeeded and replays `null`, where it threw `StepFailedException`. `ctx.SetVariableAsync(name, null)` removes the variable, where it threw. A typed `WaitAsync`, `CallAsync`, `CallChildAsync` or `MapAsync` over a job that succeeded with no result answers a succeeded outcome with no value, where it threw: `HasValue` and `TryGetValue` are false, and `ValueOrThrow()` throws the new `JobResultMissingException`, which fails a handler at once without a retry. `if (outcome.Succeeded) Use(outcome.Value)` now gets a nullable warning, since a success no longer promises a value; read it with `ValueOrThrow()` or `TryGetValue`. `GetOrSetVariableAsync` still refuses a factory that returns `null`.

**Return `Task` from a double of an Acta interface, and drop `.AsTask()`**: `IJobs`, the other operation interfaces (`IAlerts`, `ICalendars`, `IDefinitions`, `ILedger`, `INamespaces`, `IOutbox`, `ISchedules`, `ITags`, `ITenants`, `IWorkers`), `JobHandle` and the schedule extensions return `Task` where they returned `ValueTask`, as `JobContext` always has. Code that only awaits a call needs no change. A test double of one of these interfaces returns `Task.FromResult(...)`, a variable typed `ValueTask<...>` that holds such a call no longer compiles, and `.AsTask()` on one goes. In return the calls compose: `await Task.WhenAll(jobs.EnqueueAsync(a), jobs.EnqueueAsync(b))`. Pipeline behaviors, the handler delegates and `IWorkerWakeup` keep `ValueTask`.

### Additions

- An execution's event records how long the job waited to be claimed. `wait_ms` sits beside `duration_ms` on the event that ends an execution: the time between the instant the job was due and the instant a worker claimed it, in milliseconds on the database clock. Each execution has its own, so a retry measures from its own due instant and a job resumed after a sleep from its wake instant; an event with no execution behind it, and one crash recovery writes, has none. Read it in `events_view`, as `WaitMs` on an event in the list (`waitMs` over HTTP), and in a definition's performance, which answers `WaitP50Ms`, `WaitP95Ms`, `WaitP99Ms`, `SucceededWaitBins` and `FailedWaitBins` beside the duration figures. `GetDefinitionPerformanceResponse` gained the two bin lists before `Intervals`, so code that builds one positionally names its arguments.
- A signal with no value is raised in one short call, `jobs.RaiseSignalAsync(job, "approved")`, where it needed `JobPayload.None` as a third argument. A cancellation token in the third position is taken as the token: `RaiseSignalAsync(job, "approved", ct)` used to send the token as the signal's value. A call that passed the bare literal `default` as the value is ambiguous now and writes `JobPayload.None`.
- The build warns about a schedule faster than once a minute on a job that does not say what it keeps (ACTA0108). Every firing writes events, kept for `JobsOptions.Retention`, so a five-second schedule keeps millions of rows a year; the warning names the schedule and, for an interval, how many times a year it fires. State `EventRecording` on the job to clear it, and `JobRetention` too on a job that makes a new job per firing. The job is still in the manifest, so nothing stops working; a build that treats warnings as errors states the property or silences ACTA0108.
- An outbox row carries its job's ref. `AddToActaOutboxAsync` returns the `JobRef` of the job the relay enqueues for the row, minted at staging, so a producer can store it in the same transaction and follow the job by it afterwards; it returned nothing before, and a call that only awaits it compiles unchanged. A producer that writes the row itself puts a uuid of its own in `job_ref`. An `IdempotencyKey` is now optional on a staged request: the ref makes a redelivery safe, and a row redelivered after the relay stopped is settled onto the job that holds its ref. A key still deduplicates as on a direct enqueue, and a row whose ref already names a different job is quarantined at once. `ListQuarantinedOutboxItem.IdempotencyKey` is nullable.
- A step can ask before it repeats. `ctx.RunStepWithCheckAsync(name, body, check)` asks the check when the step was started and never recorded, the window a crash leaves between an outside effect and its record; a value the check finds is recorded as the step's result, and the body does not run. It is one of three guards, with an idempotency key at the provider and an at-most-once step, and it is not exactly-once: the developer guide says what it does not cover. A wait inside its body fails the job at once. The step metric `acta.steps` gains the outcome `found`.
- Under Native AOT a host refuses to start when a job's JSON input or result type has no metadata in the context, and names every one, where the first enqueue of each used to throw. A handler with several input parameters is a build error, ACTA0107, in a project where the AOT analyzer runs (`PublishAot` or `IsAotCompatible`): its input record is generated, and no context can describe a generated type.
- PostgreSQL 17 is supported. Nothing in Acta's SQL needed 18; the conformance suite now runs on 17, 18 and 19 in CI. The release validation and the benchmark stay on 18.
- A result that may be absent is declared on the handler, `Task<Customer?>` or `Task<int?>`, and read with `TryGetResultAsync` or `TryGetValue`. `Task<int?>` used to declare a nullable result type and warn at build; it now declares an `int` result, as `Task<Customer?>` declares a `Customer`. A job already declared `Task<int?>` reads as changed on its next deploy, since its stored result type name moves to `int`.
- `JobOutcome<TResult>` and `SignalWaitOutcome<T>` gain `HasValue`, and `SignalWaitOutcome<T>` gains `TryGetValue` and `ThrowIfTimedOut()`. `HasValue` is true exactly when `TryGetValue` is, so a handler can tell a stored `0` from no value, and a raise that carried a value from one that did not.
- A result that serializes to JSON `null`, from a custom converter or a null `JsonElement`, stores nothing, as a CLR `null` does. The same holds for a variable set through the typed `SetVariableAsync`.
- `MapOutcome<TKey>` and `MapItemOutcome<TKey>` are built by Acta only: their public constructors and `init` setters are gone, as on the other outcome types. `var (key, outcome) = item` still works.
- The OpenAPI document names a contact, Acta and its issues page, and its operation summaries are labels with no trailing period, which is how tools render them in menus and tables. A client generated from the document keeps its method names; only the summary text moves.
- A job read states the size and format of what it does not carry: `InputByteLength`, `ResultFormatId` and `ResultByteLength` beside `InputFormatId`, null and 0 while there is none. A caller can tell that a result exists, and how large it is, without fetching it.
- The dashboard downloads any payload. A job's input, its result and each checkpoint value the page lists has a Download that saves it straight from the server to a file named from the job's ref, whatever its size or format. The dashboard shows a payload inline up to 256 KiB, a limit of its own that does not move with `MaxInlinePayloadBytes`, and reads a checkpoint's value only when its row is opened.
- The job page lists each execution's steps. Under an execution's name in the Activity timeline, one line names the steps that execution recorded, in order, so a retry shows which steps ran again and which did not: a step reused from an earlier execution does not appear under the later one. A step an execution began and did not finish reads "started", beside the execution's own error, and is never marked as failed. A line past eight steps keeps the newest eight and folds the earlier ones behind "+N earlier". The steps come from the existing `GET /jobs/{jobRef}/steps` read, the newest hundred of a job.
- Acta Verify adds two fault scenarios: `check-step`, a step with a check that finds its effect after a crash on a sink that is not idempotent, and `outbox-keyless-redelivery`, outbox records staged without a key, delivered again and found by the ref their staging returned.
- A `JobRef` converts to its `Guid`, and that `Guid` converts to a `JobLookup`, as a `JobRef` and a handle do. A ref that travelled as a plain `Guid`, through a column of your own, a message, or a call that cannot carry `JobRef`, passes to every `IJobs` call as it is: `await jobs.RaiseSignalAsync(refGuid, "approved")`. A ref is unique across namespaces, so it reaches its job from any of them.
- `j.DoNotRetry<TException>()` in `UseActa` declares an exception type that ends a job at once. A handler that throws it, or a type derived from it, fails at once with no retry, no failure charged and reason `non-retryable-exception`, as `NotSupportedException` always has; a permanent job fails that firing and returns to `Idle`. `ctx.EndsJob(ex)` answers true for it, so a compensating catch runs. Only the thrown exception is matched, never one it wraps, and Acta's own `sys.` jobs keep the built-in list. Nothing new is built in: an `ArgumentException` is still retried until the application declares it. A declared type thrown by an attempt that was already cancelled is left to the retry budget.
- A read that finds no job for a ref says what may have happened to it. A ref Acta mints is a version 7 Guid that holds the time it was minted, so the typed reads and waits that throw for a missing job (`GetResultAsync<T>`, `GetInputAsync<T>`, `WaitAsync`, and the same calls on a `JobHandle`), the 404 of the HTTP job routes in its `detail`, the CLI and the dashboard's job page name that time and the causes that fit: the job's retention or a purge, or, for a ref minted moments ago, a transaction that has not committed. It is a hint, not proof, and does not claim the job existed. A lookup by id or by idempotency key, and a ref Acta did not mint, get the plain message, and the typed reads share one form, `No job matches job_...`, where their wording differed. `JobLookup.NotFoundHint()` answers the hint for a lookup of your own. A lookup converted from an `EnqueueJobResponse`, a handle included, keeps the response's ref beside its id, so a handle on a job that is gone names its ref.

### Fixes

- On SQL Server, a control operation locks a job's state row before its job row. Each of them (restart, cancel, pause, resume, reschedule, reprioritize, reset state, update input, record note, purge) reads the two rows in one statement, and the server was free to read the job's row first. Without read committed snapshot that read holds a shared lock, so a restart of an expired finished job could deadlock with the retention delete, which takes the state row first; the loser was retried. Each statement now states its join order. CI on SQL Server 2019 with snapshot off caught it.
- The error for an input type that several jobs share names the fix that works: the job's generated call, or the namespace when one job is registered in several. It advised the namespace even where every candidate was in the same one.
- SQLite's migration history stores when a migration was applied as an integer, as every other instant on SQLite is stored. It was text.
- Restarting a child no longer costs its parent retry attempts. The restart puts the parent's wait for that child back to pending, so the parent's next replay waits for the child to land again, uncharged, where it read a result the restart had cleared, threw, and was retried on its budget; a parent declared with `MaxAttempts = 1` failed for good. An expired wait stays expired, and a bounded wait keeps its deadline: a child restarted after that deadline has passed is timed out and cancelled when the parent next runs, as an unfinished child past its deadline always was.
- Retention's job sweep seeks the expired jobs through an index on their retention date, `ix_jobs_state_retention` on `jobs_state`, where it walked the namespace's jobs from newer to older and read past every job still kept on its way to the expired ones, so short-lived work beside a large long-kept history was swept late. It now reads the expired jobs alone, oldest date first, and keeps its place between passes so it moves on past the ones a guard keeps. A job keeps the date it landed with: raising a definition's `JobRetention` no longer holds back jobs that finished before the change.
- Retention keeps a finished child until its parent is due. A child used to expire on its own date once its parent had finished, and children finish first, so a parent that waited a month on an approval lost its children a month before it went: its page showed none, and a restart ran them again. A child is now kept until its parent has finished and the parent's own retention is due, and a tree drains from the leaves up as before. A child declared with a shorter retention than its parent stays as long as the parent. The rule reads the direct parent only.
- SQLite sent a batch's bytes as base64 inside a JSON parameter, in batch enqueue, in a batch of completions and at deploy, and paid for it in memory and time: a batch enqueue of 64 inputs of 1 MiB each took 2.7 GB and about five seconds. The bytes now travel as one binary parameter, and the same batch takes under half a gigabyte and about 0.6 seconds. Nothing stored changes.
- SQL Server read a large stored value in time that grew faster than the value: 32 MiB took four seconds and 64 MiB twenty-two. The driver's asynchronous row read is the cause, and Acta now reads a row that carries a stored payload synchronously on SQL Server: a job's input or result, a step's result, a variable. The same 32 MiB then reads in about 0.13 seconds. Every other read, and PostgreSQL and SQLite, are unchanged. Microsoft.Data.SqlClient 7 carries its own fix behind two process-wide switches that a host may set; Acta sets neither.
- `ctx.EndsJob(ex)` answers false for every exception once a write of the attempt was refused because another execution holds the job. It answered true for a failure that would have ended the job, so a compensating catch could run in an attempt that no longer owned it.
- The worker's log for a permanent job whose firing a non-retryable exception ended said "the job failed for good". It says the firing failed and the job is idle until its next firing, which is what happened.

### Evidence

The engine was certified with the Acta Verify release suite on PostgreSQL, SQL Server, and SQLite, reported in [`docs/reference/benchmark.md`](./reference/benchmark.md) and on [useacta.net/benchmark](https://useacta.net/benchmark). The run's commit is `0907b3af4`. Five source files changed after it: the text of SQLite's refusal of an earlier candidate's file, `DbParams.JsonIdArray` taking a list of ints with the same output, `JobRequestBuilder.Deduplicate` renamed to `IdempotencyKeyFor`, and two doc comments. Ten SQL Server statements also state their join order now, the lock-order fix under Fixes: the SQL Server suite passed with read committed snapshot on and off after it, its race test passed alone in 329 of 330 runs with snapshot off, and the server recorded no deadlock in any of them. Everything else changed after it is CI configuration, the page generator, tests, the how-tos and documentation, and the full gates passed on the tagged tree.
- **Result.** Every correctness, fault, and chaos scenario passed on every database, every trial's ledger passed the certification checks, and every performance floor held, with no rerun. The report's verdict is PASS.
- **Chaos certification.** On the shipped lease timings, 1,000,000 jobs on PostgreSQL and on SQL Server with a worker killed every 5 s: 79 busy kills reclaimed on PostgreSQL and 80 on SQL Server. SQLite passed at 10,000 jobs, with 52 busy kills reclaimed.
- **Throughput.** Four PostgreSQL workers polling held 15,000/s offered in three 30 s passes and in the 120 s confirmation, completing 14,841 fully executed, durably completed jobs per second with p99 1.5 s. One worker, woken in process, completed 7,500 a second with p99 55 ms. SQL Server held 5,000 a second on four workers (4,999, p99 926 ms) and on one (4,994, p99 774 ms). SQLite held 250 on one worker, with p99 185 ms. Both PostgreSQL sixteen-worker ladders held every written rate up to 15,000/s: 15,274 a second on two namespaces with p99 1.2 s, and 15,368 on one with p99 877 ms.
- **Drain.** Eight workers drained a backlog of 1,000,000 jobs at 85,807 a second on PostgreSQL and 43,111 on SQL Server (the steady rate on the database clock, median of three passes); one SQLite worker drained its backlog at 5,508.
- **Compared with rc.14.** `acta-verify compare` sets every scenario beside rc.14's run. All 218 scenario runs the two share passed both times, and of the measured cells 16 read faster, 48 the same, and 27 slower, from one run each. Twenty-four of the twenty-seven are p99s at rates both runs held, inside their floors and not rerun. Three are drain rates, and each was run again alone: SQLite's drain read 7,337 a second across twelve passes, above rc.14's 6,230; SQL Server's four-worker drain read 33,248 across four runs, within 4% of rc.14's 34,482; SQL Server's one-worker drain, run on both releases back to back, read 14,363 on rc.14 and 13,889 on rc.15. That last gap, 3.3%, is real: rc.15 adds an index on a job's retention date, which every landing job maintains, and records how long each execution waited.
- **The retention index.** Before it was kept, SQL Server's and SQLite's drains were run with and without it in mirrored order: 4.6% slower with sixteen workers, 1.6% with four, and 1.6% on SQLite, each inside the spread of its own runs, with no deadlock and no failed scenario.
- **PostgreSQL versions.** The PostgreSQL conformance suite passed on 17 and on 19.0 as well as on 18; the release run and the benchmark are on 18.
- **useacta.net.** The homepage states 14,841 fully executed, durably completed jobs per second on four PostgreSQL workers. The benchmark report is a page of the site.
- **Release record.** The run's bundle is `20261121T145105100Z-97001dd0f9df40ffaeb8d1e6b8fd0649`, and the `result.json` line of its `checksums.sha256` is `8fa44973997f763e1c4d36ecf9e83622489fc9cfcde75c566bc8e7f4a10b97a1`. The gates on the tagged tree: the build, the formatter, the generated-file check, the fast suite, the three conformance suites, Verify's own tests, every runnable how-to, the Native AOT publish, the package smoke test, and the dashboard's unit, build, size and smoke checks.

## 1.0.0-rc.14

Tagged 2026-11-18. rc.14 gives every persisted code its final name and id before the 1.0.0 freeze, folds the candidates' migrations into one baseline, and settles what the events of a sleep, a raise, a child wait and a startup release store. The schema changes: a database an earlier candidate provisioned is dropped and reprovisioned.

### What a consumer must change

**Drop and reprovision every database an earlier candidate provisioned**: the baseline is re-cut, one migration in place of rc.12's history, and nothing translates it. No table, column, index or constraint is added, dropped or renamed; what changed is the stored id of the codes below.

**Drain a producer's outbox before upgrading**: an outbox row stores the priority it was staged with, and one staged at `bulk` (0) or `critical` (85) carries an id rc.14 does not take: the relay refuses it on every attempt and quarantines it once its retries are spent. The outbox table itself is unchanged.

**Rename the codes that changed**, in a request body, a query string, and any text matched against a view or a response:

| Family | Was | Is |
|---|---|---|
| event | `job.input-amended` | `job.input-updated` |
| schedule full behavior | `drop` | `skip` |
| overdue decision of a calendar publication | `discard` | `skip` |
| schedule expire action | `discard` | `continue` |
| firing failure policy | `pause-scheduling` | `pause` |
| alert profile | `on-terminal` | `on-final-failure` |
| alert delivery status | `retry-after` | `retrying` |
| schedule evaluation status | `evaluation-error` | `failing` |
| checkpoint kind | `child-latch` | `child` |
| alert profile | `sys-critical` | `critical` |

The C# members follow: `EventCode.JobInputUpdated`, `ScheduleFullBehaviorCode.Skip`, `OverdueDecisionCode.Skip`, `ScheduleExpireActionCode.Continue`, `FiringFailurePolicyCode.Pause`, `AlertProfileCode.OnFinalFailure`, `AlertProfileCode.Critical`, `AlertDeliveryStatusCode.Retrying`, `ScheduleEvaluationStatusCode.Failing` and `CheckpointKindCode.Child`. What each does is unchanged: an expired occurrence is skipped under either expire action, and `Continue` and `Pause` say what the schedule does next.

**Rename `DefinitionTenantRequirementCode` to `TenantRequirementCode`**, in C# and in a client generated from the OpenAPI document, whose schema carries the name. Five code kinds lose their `job-` prefix with it and read `checkpoint-kind`, `checkpoint-status`, `definition-status`, `step-status` and `tenant-requirement`.

**Read `IsFinished` where code read `IsTerminal`** on a `JobStatusCode`, and `ReleasedChildWaits` where a test read `ActaRecoveryReport.ReleasedChildLatches`.

**Filter and read events by `entity`**: `ListEventsQuery.EntityKind` and `ListEventsItem.EntityKind` are `Entity`, the HTTP filter is `?entity=`, and an event in a response carries `entity`. A client that still sends `entityKind` is refused with a 400 that names it. `EntityCode` keeps the kinds an event can be about, `alert`, `calendar`, `definition`, `job`, `namespace`, `tenant` and `worker`. The filter refuses the ones it drops, `checkpoint`, `event`, `lane`, `lock`, `schedule`, `step` and `tag`, which no event ever carried.

**Send only the query parameters a route declares**: the HTTP API answers 400 `Unknown query parameter 'job'.` for one it does not, where it ignored it and answered as if no filter had been sent. `GET /events?job=...` therefore no longer returns a namespace's whole timeline; the filter is `jobRef`, and the OpenAPI document lists each route's parameters. A name matches in any case.

**Expect `already-in-state` from a schedule pause or resume that changes nothing**: pausing a schedule already paused until the same instant, and resuming one that is not paused, answered `applied` and recorded a second `schedule.paused` or `schedule.resumed`. They answer `already-in-state` and record nothing, as a repeated job pause does. A pause with another end still applies.

**Read whether a raise released the job from `job.resumed`**: `job.signal-raised` carried `"reason":"signal-released"` on every accepted raise, one the job was not parked on included. Its details now name only what was raised, the signal (`{"signal":"approved"}`) or the child and how it ended. `job.resumed`, written only when the raise released the job, keeps the reason.

**Find a durable sleep under `job.slept`**: a sleep wrote the events of a durable wait, `job.execution-yielded` with the outcome `suspended` and `job.suspended` with `"to":"ready"` in its details. It now writes the outcome `slept` and its own event, `job.slept`, both with the reason `handler-slept` where they read `handler-suspended`. `job.suspended` is a wait on a signal or on child jobs and nothing else, and neither event's details carry `to`. The `acta.executions` and `acta.executions.duration` metrics tag a sleep `outcome="slept"`, where it counted under `suspended`.

**Read `process-ended` on a job a SQLite start released**: a host starting on SQLite releases the jobs of this machine's workers whose process has ended, and their `job.execution-orphaned`, or `job.failed` on the last attempt, read `"reason":"lease-expired"` and "Worker lease expired; reclaimed by crash recovery." though no lease had run out. They now read `"reason":"process-ended"` and "Worker's process ended; released when this host started.", however long the host was down; the reclaim of a job whose worker no start released, one still running or on another machine, reads `lease-expired` as before. The recovery log line counts `jobs reclaimed`, where it said `jobs reclaimed after their lease expired`.

**Read a job's ref as the actor of what its own handler did**: the `alert.resolved` of `ctx.ResolveAlertAsync` and the `job.state-reset` of `ctx.ResetStateAsync` stored the job's internal number as the actor (`"34"`). They store its ref (`job_...`), the identity every other surface shows.

**Read a child wait by the child's name**: for a wait on a child, `ActiveWait.Name` of `ExplainAsync` and of the lineage map, and `name` in the details of `job.wait-expired`, were the wait's internal name, `sys.child.42`. They are the name the parent gave the child, and `sys.child.{id}` only where it gave none; `job.wait-expired` also carries the child's ref as `child`. A checkpoint row keeps `sys.child.{id}` as its own name. `jobs explain --json` adds the child's ref to `activeWait` as `childJobRef`.

**Name a priority, an alert profile and a tenant requirement where code left one to `default`**: id 0 is `unspecified` in every family, where it was `bulk`, `none` and `optional` in these three, so `default(JobPriorityCode)` is no longer `Bulk` and `default(AlertProfileCode)` no longer `None`. `Unspecified` is never stored: an enqueue or a reprioritize with it is refused, with a 400 over HTTP, a `[Job]` that declares it is a build error (ACTA0105), a hand-built `JobDescriptor` with it fails registration, and a definition override of it overrides nothing. What `[Job]` defaults to is unchanged.

**Set `Enabled = false` to switch an alert channel off**: `AlertChannelOptions.Status` and `AlertChannelStatusCode` are gone, and `o.Enabled = false` does what `o.Status = AlertChannelStatusCode.Disabled` did. `[ReservedCodeRange]` is gone too; only Acta's own event family used it.

**Pass an instant to `IJobs.RescheduleAsync`, `ISchedules.PauseAsync` and `ICalendars.PreviewAsync` as a `DateTimeOffset`**: the three took a `DateTime?` and take a `DateTimeOffset?`, as every other method that takes an instant does. A `DateTime` argument still compiles. One whose `Kind` is `Unspecified` now converts as local time, as C# converts it, where it was read as UTC; pass a UTC `DateTime` or a `DateTimeOffset` to say which instant is meant. The HTTP API is unchanged: a body's instant with no offset is UTC.

**Take a raw id from [code-families.md](./reference/code-families.md), or read a view's decoded column**: the ids below changed, so SQL of your own that compares one needs the new value. The views decode every code by name, and their columns are unchanged.

| Family | Ids |
|---|---|
| `JobPriorityCode` | `bulk` 10 (was 0), `critical` 90 (was 85) |
| `AlertProfileCode` | `none` 10, `on-failure` 20, `info` 30, `on-final-failure` 40, `critical` 50 (each was ten lower) |
| `TenantRequirementCode` | `optional` 10, `required` 20, `forbidden` 30 (each was ten lower) |
| `CheckpointStatusCode` | `succeeded` 100, `set` 110, `consumed` 120, `expired` 150, `failed` 200, `cancelled` 220 |
| `AlertDeliveryStatusCode` | `suppressed` 150 (was 30) |
| `CalendarStatusCode` | `superseded` 150 (was 30) |
| `ScheduleStatusCode` | `orphaned` 240 (was 230) |
| `MisfireStrategyCode` | `skip` 10, `catch-up-once` 20 (they changed places) |
| `EntityCode` | 1 to 7, in code order |
| `EventCode` | 1 to 49, in code order; a new event takes the next id |

### Additions

- `ctx.PauseAsync`, `ctx.RescheduleAsync` and `ctx.RescheduleUntilAsync` carry `[DoesNotReturn]`, as `ctx.FailAsync` and `ctx.CancelAsync` do: each of the five ends the attempt by throwing, and a null check that ends in one narrows the value after it.
- `ctx.ResolveAlertAsync(key, reasonMessage, ct)` records why a handler resolved an alert: the reason follows the alert's ref in the `alert.resolved` event's message, as it does for `IAlerts.ResolveAsync`. The call without a reason is unchanged.
- The control CLI's `cancel`, `pause`, `resume`, `restart`, `signal`, `clear-signal` and `debug` take `--actor <name>`, and record the operating system's user name without it, so their events carry an actor, where they carried none.
- The teaching programs are how-tos, and their folder is `learn/`, where it was `concepts/`: each is also a page at useacta.net/learn, generated from the program. `acta-verify learn` runs them before a release, where the verb was `acta-verify concepts`, and reads the lines `learn/runs.json` awaits.

### Evidence

The engine was certified with the Acta Verify release suite on PostgreSQL, SQL Server, and SQLite, reported in [`docs/reference/benchmark.md`](./reference/benchmark.md) and on [useacta.net/benchmark](https://useacta.net/benchmark). The run's commit is `d74d9393e`, and the commit after it changes documentation and the site, so the evidence stands for the tag.
- **Result.** Every correctness, fault, and chaos scenario passed on every database, every trial's ledger passed the certification checks, and every performance floor held, with no rerun. The report's verdict is PASS.
- **Chaos certification.** On the shipped lease timings, 1,000,000 jobs on PostgreSQL and on SQL Server with a worker killed every 5 s: 84 busy kills reclaimed on PostgreSQL and 83 on SQL Server. SQLite passed at 10,000 jobs, with 48 busy kills reclaimed.
- **Throughput.** Four PostgreSQL workers polling held 15,000/s offered in three 30 s passes and in the 120 s confirmation, completing 14,904 fully executed, durably completed jobs per second with p99 1.0 s. One worker, woken in process, completed 7,500 a second with p99 53 ms. SQL Server held 5,000 a second on four workers (5,012, p99 956 ms) and on one (5,003, p99 1.0 s). SQLite held 250 on one worker, with p99 104 ms. Both PostgreSQL sixteen-worker ladders, which start at 12,500/s since rc.12, held every written rate up to 15,000/s: 15,160 a second on two namespaces with p99 470 ms, and 15,230 on one with p99 1.4 s.
- **Drain.** Eight workers drained a backlog of 1,000,000 jobs at 87,113 a second on PostgreSQL and 46,595 on SQL Server (the steady rate on the database clock, median of three passes); one SQLite worker drained its backlog at 6,566.
- **Compared with rc.12.** `acta-verify compare` sets every scenario beside rc.12's run. All 219 scenario runs the two share passed both times, and of the measured cells 20 read faster, 58 the same, and 14 slower, from one run each. The fourteen are p99s at rates both runs held, inside their floors and not rerun: the largest are PostgreSQL's enqueue of one job per call, 170 ms against 26 ms at 10,000/s, and sixteen workers woken through Redis, 521 ms against 120 ms on PostgreSQL and 1.7 s against 478 ms on SQL Server. The benchmark report names them all.
- **useacta.net.** The homepage states 14,904 fully executed, durably completed jobs per second on four PostgreSQL workers. The benchmark report is a page of the site.

## 1.0.0-rc.12

Tagged 2026-11-17. rc.12 gives every exception Acta defines one base, answers every bounded wait with an outcome, names the calls that send and wait for jobs after their `IJobs` twins, keeps a signal's first value, and fails a job at once on a name or a stored value no retry can fix. The schema changes by migrations on rc.11's that re-create routines and the events view and change no table or row: an rc.11 database is migrated where it stands.

### What a consumer must change

**Catch `ActaException` to catch every exception Acta defines**: each one derives from it, and the control flow a wait, sleep, reschedule or ctx control call throws derives from `JobControlException` under it. Six types lose their .NET base: `InvalidQueryException` and `InvalidPageCursorException` are no longer an `ArgumentException`, and `HandlerActivationException`, `ScheduleEvaluationException` and `CalendarUnavailableException` are no longer an `InvalidOperationException`, so a `catch (ArgumentException)` around a query or a `catch (InvalidOperationException)` around a schedule preview names the type, or `ActaException`, instead. Argument checks, misuse, parse formats and cancellation still throw .NET's own types.

**Call `ctx.RescheduleAsync`, `RescheduleUntilAsync`, `FailAsync`, `CancelAsync` or `PauseAsync` where a handler threw the control exception itself**: the constructors of `RescheduleJobException`, `HandlerFailException`, `HandlerCancelException` and `HandlerPauseException` are internal, and only Acta derives from `JobControlException` and `HandlerControlException`. The types stay public, so a catch can still name them. A home-made subclass, which the worker failed as an unhandled exception, no longer compiles.

**Let a wait's, a sleep's or a ctx control call's exception through a catch**: a handler that catches the `JobControlException` one of them throws and then returns normally fails at once, with no retry and a message that names the call, where it succeeded as if the call had returned. A `finally` that runs as the exception unwinds is unaffected.

**Catch `JobWaitTimeoutException` where code caught `TimeoutException` from `ThrowIfFailed()` or `ValueOrThrow()`**: an outcome whose wait ended before the job did throws it, with the job's `JobId` and `JobRef`, so the timeout is an `ActaException` too.

**Filter a compensating catch on `ctx.EndsJob(ex)`**: the filter the guides showed, `ctx.IsLastAttempt || ex is StepFailedException`, also ran the compensation when a step merely waited on the last attempt, and missed `NotSupportedException` and `NotImplementedException`. `catch (Exception ex) when (ctx.EndsJob(ex)) { ...; throw; }` reads the worker's own rule for what ends a job.

**Rename the calls that send and wait for jobs**: a handler's call is now the `IJobs` call with `Child` after its first verb, and *call* means send a job and wait for its outcome, while *run* stays for work done here, such as `RunStepAsync`. Each behaves as before.
- `jobs.RunAndWaitAsync` → `jobs.CallAsync`
- `ctx.StartChildAsync` → `ctx.EnqueueChildAsync`
- `ctx.ExecuteChildAsync` → `ctx.CallChildAsync`
- `ctx.JoinAsync` → `ctx.WaitChildrenAsync`
- `ctx.TryWaitChildAsync(child, timeout)` → `ctx.WaitChildAsync(child, timeout)`

**Enqueue each child and wait for them where a handler called `ParallelAsync`**: `ParallelAsync`, `ParallelBuilder` and `ParallelOutcome` are gone. One `EnqueueChildAsync` per child and one `WaitChildrenAsync` do the same, and they take generated calls and options. Finish the parents that use `ParallelAsync` before upgrading: their children are keyed `group/branch`, a name `EnqueueChildAsync` refuses, so a replay under the new code would start them again.

**Pass a generated call where a handler called `CallChildAsync<TInput, TResult>(name, input)`**: the hand-typed input forms are gone. `ctx.CallChildAsync(name, ShippingJobs.PrintLabel(input))` types the outcome by the call, as `jobs.CallAsync` does.

**Expect a failed child to fail its parent at once**: in a handler, `ThrowIfFailed()`, `ThrowIfAnyFailed()` and `ValueOrThrow()` on a waited job now fail the job with no retry (reason `non-retryable-exception`), since a retry would read the same failed child. To recover, restart the child, then the parent once the child has succeeded.

**Read the outcome of a bounded signal wait, and call `WaitSignalAsync` where a handler called `TryWaitSignalAsync`**: a wait that can time out answers an outcome. `WaitSignalAsync(name, timeout)` returns a `SignalWaitOutcome` and `WaitSignalAsync<T>(name, timeout)` a `SignalWaitOutcome<T>`, as `WaitChildAsync(child, timeout)` returns a `JobOutcome`, and `TryWaitSignalAsync` is gone. A timeout no longer cancels the job with reason `wait-timed-out`: branch on `TimedOut`, or call `ThrowIfTimedOut()` (`ValueOrThrow()` on the typed outcome) to fail the job at once with `SignalWaitTimeoutException`, with no retry and no budget spent. A bounded wait awaited as a statement still compiles and now carries on past its deadline, so write `(await ctx.WaitSignalAsync(name, timeout, ct)).ThrowIfTimedOut();` there; a typed one that read the value stops compiling until it reads `Value` or `ValueOrThrow()`. An unbounded signal wait replayed over an expired one fails the job the same way, and an unbounded `WaitChildAsync` there resumes with the `TimedOut` outcome, where both cancelled the job.

**Apply the migrations to every rc.11 database before an rc.12 worker starts**: `<app> jobs migrate`, `{Provider}Migrations.ApplyAsync` or the provider's schema script applies each migration from `M20261114214847_keep_first_signal_value` to `M20261115163733_name_the_raised_signal`, and `MigrateOnStartup` does in development ([migration ownership](./operator-guide.md#migration-ownership)). They re-create installed routines and the events view and change no table or row, so an rc.11 worker runs on against the migrated database and the deploy can roll. On PostgreSQL and SQL Server, where the raise is an installed routine, an rc.11 host runs the new one as soon as the migration lands, and until it rolls to rc.12 it answers a repeat raise with the same value 404 over HTTP, since rc.11 maps an already-in-state answer to not found.

**Raise a signal once per value**: a signal keeps the value of its first raise. Raising it again with the same value answers `AlreadyInState` (200 over HTTP), after the job finished too, and with another value, or at a wait that expired, `Rejected` (409), and none of them writes anything, where a raise replaced the stored value and a late one answered `Applied` with an event saying it changed nothing. A permanent job that waits on one signal name every fire puts the period in the name, or resets its state as its last action, as its steps already need. A child's latch still takes each landing of the child.

**Expect `AlreadyInState` from a pause of a paused job and a cancel of a cancelled one**: both answer `AlreadyInState` (200 over HTTP, exit 0 from the CLI) and write nothing to the job, no event and the version unchanged, where a repeat pause answered `Applied` with a second `job.paused` event and a new version, and a repeat cancel answered `Rejected` (409, exit 1). A repeat cancel still walks the job's descendants, so it still finishes a walk a crash cut short. A cancel of a Succeeded or Failed job stays `Rejected`.

**Name `ct:` where code passed a token to `UpdateInputAsync` by position**: the amend takes `expectedVersion` before the token, as the other job verbs do, and answers `VersionConflict` with the current version when it is stale; `PUT /jobs/{jobRef}/input` takes `expectedVersion` too, and the response carries `version`. An applied amend now moves the job's version, a deploy that changes a permanent job's input moves it as well, and an amend of a job with no input answers `Rejected` through `IJobs`, as it already did over HTTP.

**Expect a restart to reopen the wait that ended its job, and to refuse a job past its Strict deadline**: restarting a job a timed-out signal wait ended, failed by `ThrowIfTimedOut()` or cancelled on expiry by an rc.11 worker, clears that expired wait, so the restarted job waits again, a duration under a fresh bound and an instant until it, and a raise after the restart counts, where the job met the same expired wait and ended again at once. A timeout the handler went past stays expired. The restart reads the job's last failure to know the wait: an rc.11 cancel recorded below the `Audit` level, or a job whose events retention purged first, meets the expired wait again and fails with `wait-timed-out`, which a second restart reopens. A restart of a job past its Strict deadline answers `Rejected` with the job's status, where it applied and admission cancelled the job again; a new job is the way to try again.

**Return a reference where a handler returned a result over `MaxInlinePayloadBytes`**: such a result now fails the job for good (reason `non-retryable-exception`), as a null or unserializable result does, where the job succeeded with its result dropped and reason `result-oversized`, which no event carries any more. Store a large result yourself and return what finds it.

**Expect a broken name, or a stored value the code cannot read, to fail the job at once**: a step, variable, signal, timer, child or group name that breaks the name rule throws an `ActaException` at the call, where it threw `ArgumentException` and the job retried it until its budget ran out; the build refuses such a name when it can already see it (ACTA0152, an error). A raised signal value the waiting type cannot read throws `SignalValueContractMismatchException`, and a stored step result the current type cannot read `StepResultContractMismatchException`, and both now fail the job on the first attempt, where they retried. A signal timeout fails with reason `wait-timed-out` where it said `non-retryable-exception`.

**Expect an enqueue whose deduplication key another tenant's job holds to be refused**: it answers `EnqueueRejectionReason.TenantMismatch` (409 over HTTP), naming neither the job nor the tenant, where it answered that job's ref as `Deduplicated`. A held job or a caller with no tenant still matches. Apply the migrations `M20261115084424_refuse_cross_tenant_dedup`, `M20261115090220_answer_the_checked_dedup_job` and `M20261115144345_seek_a_held_job`. Compose tenant keys with `DeduplicationKey.ForTenant`.

**Read `eventCode` where a script read `event` from `jobs events --json`**: each event's code is `eventCode`, the name the HTTP API gives it.

**Count `reused` where a dashboard counted the `acta.steps` outcome `replayed`**: a step answered from its record is tagged `reused`.

**Read the wakeup meters' tag values in kebab case**: `acta.wakeup.*` tags its channel `worker-namespace`, `all-worker-namespaces` or `job-completion`, its reason `work-available`, `horizon-changed` or `job-finished`, and a wait's result `signaled` or `timed-out`, as every other Acta tag value is spelled, where they were written with underscores.

**Read `JobsOptions.LeaseTtl` where code read `LeaseTtlSeconds`**: the lease window is a `TimeSpan`, as every other duration on `JobsOptions` is; `LeaseTtl.TotalSeconds` gives the number the old property did.

**Read `ExplainJobLease.WorkerDead` where code read `WorkerStale`**: the flag says recovery has marked the lease holder dead, which the worker list's `Stale` does not; it is `workerDead` over HTTP and in `jobs explain --json`.

**Pass `Finished` where code passed `ListJobsQuery.TerminalOnly`, and `finished` where a request sent `terminalOnly`**: true lists the finished jobs, Succeeded, Failed and Cancelled, as before, and false now lists only the unfinished ones, where it listed every job, as null does. The jobs list ignores a query parameter it does not know, so a request that still sends `terminalOnly=true` lists every job.

**Pass a job or a worker ref where code passed a numeric id to a list filter**: `ListEventsQuery` takes `Job`, `LineageRoot` and `Worker` where it took `JobId`, `LineageRootJobId` and `WorkerId`, `ListAlertsQuery` takes `Job` for `JobId`, and `ListJobsQuery` takes `Parent` for `ParentJobId`, each in the same position. A job filter is a `JobLookup`, so `new ListEventsQuery(Job: order.JobRef)` reads a timeline with no id lookup first, and `JobLookup.ById(id)` still passes an id; the worker filter is a `WorkerRef`. A filter that names no job or worker answers an empty page, with a total of 0 when `IncludeTotal` asks for one. The HTTP filters are unchanged.

**Drop `StaleWorkerAfterSeconds` from a `GetOverviewQuery`**: `ILedger.GetOverviewAsync` counts a worker stale, and leaves its executors out of `ExecutorCapacity`, against this deployment's lease window, `JobsOptions.LeaseTtl`, as `GET /overview` and the worker list's `Stale` do, where a C# caller got a 180-second default whatever the lease. A second positional argument now sets `DueSoonWindowSeconds`: `new GetOverviewQuery(ns, 600)`, which set the stale window, still compiles and counts schedules due in the next ten minutes instead, so drop that argument.

### Additions

- A `job.signal-raised` event says which signal or child in its details: an operator's raise adds `"signal":"approved"` beside its reason, and a child's end, from its completion or from a cancel, retire or recovery, adds `"child":"job_..."`, the child's ref, and `"status"`, `succeeded`, `failed` or `cancelled`. A timeline with two signals or two children no longer has to tell them apart by message or actor. Migration `M20261115163733_name_the_raised_signal` re-creates `raise_job_signal` and `complete_executions` on PostgreSQL and SQL Server.
- `JobContext.EndsJob(Exception)` answers whether an exception, left uncaught, ends the job with no further attempt.
- `ctx.FailAsync` and `ctx.CancelAsync` carry `[DoesNotReturn]`, so a null check that ends in one narrows the value after it.
- `ACTA0151` warns at build time about a catch in handler code that can take the control flow of a wait, sleep, reschedule or pause: one that catches `Exception`, `ActaException` or `JobControlException` around such a call, a helper handed the context, or a pipeline behavior's `next()`, with a filter that can let it in.
- An attached debugger stops on a handler's errors and no longer on its waits, sleeps, reschedules and control calls, with Acta from the packages: once per error, at the line that threw it, and for a control call the handler caught and went on from, at that call.
- `JobControlException.ReasonMessage`, moved from `HandlerControlException`, carries the reason of every control call, so a reschedule without one records none, where its event read .NET's default exception text.
- `MapAsync` takes a generated call per item, and for a job with a result answers `MapOutcome<TKey, TResult>`, whose items carry typed outcomes. Its `configure` gives every child of the map the same options.
- A generated call that reaches an input parameter, as `input: call` or through a generic helper, is enqueued by the job it names, where it threw an `ArgumentException`.
- A wait's timeout of zero or less waits the one-second minimum, and a sleep's returns at once, where both threw `ArgumentOutOfRangeException` until the job failed.
- `IJobs.GetStepResultOrDefaultAsync<T>(job, name)` reads the result a job's step recorded, as the step's replay reads it, and answers default until the step has succeeded with one.
- A handler's wait for a child that failed answers the child's own message in `JobOutcome.FailureMessage`, written into the parent's latch at the child's landing, and `ThrowIfFailed()` or `ValueOrThrow()` puts it in the failure it raises, so the parent's timeline says why its child failed. Migration `M20261115085724_carry_child_failure_message`.
- A rejected signal raise says why in `RaiseJobSignalResponse.Reason`: `job-finished`, `wait-expired`, or `value-differs`, in the HTTP 409 body and `jobs signal` too.
- `IJobs.ClearSignalAsync(job, name)` clears a signal from a finished job, or from a permanent job between firings, so its next wait for it waits again: to give a signal another value, clear it, restart the job, then raise it. It records `job.signal-cleared` with the actor, answers `Rejected` with `job-not-finished` for a live job and `system-job` for a `sys.` job, and is `DELETE /jobs/{jobRef}/signals/{name}` and `jobs clear-signal` too. Migration `M20261115101053_decode_the_signal_cleared_event`.
- `ctx.AlertAsync` answers the alert's `AlertRef`: the row it opened, or the open row a repeated deduplication key collapsed onto, so a handler can resolve it later with `IAlerts.ResolveAsync`.
- A job that succeeded after lost attempts says so in Explain's headline, `Succeeded after 1 lost lease and 2 failed attempts.`, counted from its `job.execution-orphaned` and `job.execution-failed` events since its last restart; the dashboard shows that headline.
- `GetJobResponse.LeaseLapsed` is true for an executing job past its lease on the database clock, and Explain's headline for one adds when its worker was last seen; the dashboard marks it beside the status.
- A wait that passes its deadline writes `job.wait-expired` when the job re-enters it, naming the signal or child, with its kind, name and `dueAtUtc` in the details, where the timeline jumped from the park to what the handler did next. Migrations `M20261115115355_record_a_wait_expiry` and `M20261115144330_seek_a_waited_child`.
- A child is named as its parent named it: a wait on it reads `Child 'echo' pending.`, its landing on the parent's timeline `Child 'echo' succeeded.` (`failed: ` with the child's message, or `cancelled.`, which is `cancelled: ` with the reason when the child's handler cancelled it with one), Explain's `ActiveWait` and the lineage map's wait carry the child's `ChildJobRef` and `ChildName`, and each lineage child its `ChildName`, where they read "child job 5" and `sys.child.5`. Migrations `M20261115113558_name_a_landed_child` and `M20261115114815_keep_a_child_landing_whole`.
- `ctx.ResolveAlertAsync(deduplicationKey)` resolves the open alert holding that key in the job's namespace, whichever job opened the incident, and answers whether one was open; `alert.resolved` names the job as its actor.
- `WaitSignalAsync(name, until)` and `WaitSignalAsync<T>(name, until)` bound a signal wait by a `DateTimeOffset`, stored as its expiration, so several waits share one deadline; a wait first armed at or past it times out at once.
- A sleep with no reason names its timer and the instant it lasts until on its suspend events (`Timer 'cool-down' until 2026-11-15 09:30:00Z.`), where their message was empty.
- Explain prints its instants to the millisecond (`times out at 2026-11-15 09:30:00.123Z`), as the events carry them, where it cut them to the second.
- `OutcomeUnknownException`: a step body throws it when it cannot know whether its effect happened, such as a capture that timed out after the request left. In an `AtMostOnce` step the step ends as a crash ends it, `RunStepAsync` throws `StepInterruptedException`, and neither a retry nor a restart runs the body again; elsewhere it is an ordinary failure.
- On SQLite a restart brings a killed host's jobs back at once: a starting worker with crash recovery on marks `Dead` each worker of its namespace on the same machine whose process has ended (no process has its id, or the one that has it started after the worker), lapses the leases, locks and concurrency slots of its jobs, and runs a recovery pass, where they waited three to about seven minutes for the lease. Server databases keep the lease wait.

### Fixes

- An alert for a failure the job had already recovered from could be sent: the projector reads events a lag behind, so a pass that read the failure but not yet the success delivered the alert, and the next pass resolved it after it was sent. Delivery now holds an automatic alert while its job holds a newer recovering success the projector has not read, and the next pass resolves it unsent.
- A suspended namespace refuses new roots only: a child enqueue into it passes, alone or in a batch, since a child is the work of a parent already admitted. A parent that re-entered `CallChildAsync` or a map for a child that had long finished was refused as a new enqueue, spent its retry budget and failed, and so did every job behind it in a lane. Migration `M20261115163155_admit_children_in_a_suspended_namespace` re-creates `enqueue_job` and `enqueue_jobs` on PostgreSQL and SQL Server.
- `ActaTestHost` registers an `IHostApplicationLifetime` whose tokens never fire when the test registers none, so a handler that takes the lifetime, itself or through a service, builds, where a drive failed its job with `HandlerActivationException`.
- Each expected retry logged the exception's whole stack trace at Warning, so an outage downstream filled the log with one stack per attempt. A retried attempt's Warning now carries no exception object and names the exception's type and message in `ActaDetail`, `threw on attempt (2 of 5, TimeoutException: The operation has timed out.); the job retries in 30000ms.`, and the exception with its stack follows in a Debug line, `threw on attempt (2 of 5), which the job retries.`. The Warning for an attempt that ends the job keeps the exception. Log alerts that matched the old retry text must follow.
- On SQLite a read of the control CLI (`info`, `status`, `result`, `explain`, `events`) against a database file nothing provisioned printed `no such table` and left an empty database file behind. The reads open the file read-only, create nothing, and answer ``not provisioned; run `<app> jobs migrate` `` with exit code 1, as they do for a file an earlier run left empty.
- A relay pass that quarantines an outbox row succeeds, where it failed on purpose to raise an alert: the source's status counts the row, where it kept the previous pass and read `Quarantined 0` beside it, and the source's next pass and parked commands run on the five-second cadence, where they waited out `sys.outbox`'s retry delay. `sys.outbox` keeps the alert itself, critical, kind `manual`, on the job's alert channel, deduplication key `sys.outbox.quarantine`, open exactly while the namespace's source holds quarantined rows, where it was a `first-failure` alert of the job that the next good pass closed with the rows still quarantined.
- Every execution of a map's parent started each of its children again, one round trip apiece under a lock on the parent. A replay now reads the map's children once and starts only the ones it has not started. A child already started is answered from its row, without its route, definition, tenant or payload size checked again, so a map's `child` selector and `configure` now run only for a child it starts. The wait for the children is unchanged: it asks for each in turn, and children landing in item order still resume the parent once per child.
- A claim that reached its executor with the lease runway already spent, as one queued behind a write lock held longer than the runway does, was dropped without running and left for recovery, which charged it an attempt: a job with `MaxAttempts = 1` could fail without its handler ever running. Such a claim now goes back to `Ready` at once, uncharged, with a `job.execution-yielded` event saying the runway ran out.

### Evidence

The engine was certified with the Acta Verify release suite on PostgreSQL, SQL Server, and SQLite, reported in [`docs/reference/benchmark.md`](./reference/benchmark.md) and on [useacta.net/benchmark](https://useacta.net/benchmark). The run's commit is `892222333`, and the commits after it change documentation and the site, so the evidence stands for the tag.
- **Result.** Every correctness, fault, and chaos scenario passed on every database, every trial's ledger passed the certification checks, and every performance floor held, one of them after reruns: sixteen PostgreSQL workers on one namespace at 15,000/s missed in the run, p99 2.7 s against 2.0 s, and in two reruns on the same commit, 2.3 s and 2.6 s, and held in the third, 15,586 jobs a second with p99 2.0 s. The report's verdict is PASS after reruns, and it lists every rerun. That floor sits at this machine's edge with either tree. Rerun back to back on 2026-11-16, rc.11's tree held it once in two runs and an earlier rc.12 candidate's twice, and sixteen workers on two namespaces, which held in this run, missed in all four of those runs.
- **A fix before the run.** An earlier rc.12 candidate's group wait read the children's latches once and parked on the last child still running. A parent that enqueues its children and then waits parked every time, ran twice and enqueued every child again, and on SQLite the mixed-work trial fell behind its schedule for tens of seconds in about half its runs, where rc.11's tree held it in eleven runs of eleven. The wait asks for each child in turn again; three full runs of the fixed build held, and so did this run.
- **Chaos certification.** On the shipped lease timings, 1,000,000 jobs on PostgreSQL and on SQL Server with a worker killed every 5 s: 84 busy kills reclaimed on PostgreSQL and 82 on SQL Server. SQLite passed at 10,000 jobs, with 50 busy kills reclaimed.
- **Throughput.** Four PostgreSQL workers polling held 15,000/s offered in three 30 s passes; the 120 s confirmation at 15,000 missed its p99 target, 3.7 s against 2.0 s, and the one at 12,500 held, completing 12,496 fully executed, durably completed jobs per second with p99 1.0 s. One worker, woken in process, completed 7,499 a second with p99 52 ms. SQL Server held 5,000 a second on four workers (5,001, p99 962 ms). One SQL Server worker held 5,000 in its three passes; its 120 s confirmation at 5,000 missed, p99 11 s, and the one at 2,500 held, 2,501 with p99 94 ms. Rerun on the same commit, the confirmation at 5,000 held, 5,000 a second with p99 559 ms. SQLite held 250 on one worker, with p99 128 ms, and its mixed work at 80 a second, with p99 1.2 s.
- **Drain.** Eight workers drained a backlog of 1,000,000 jobs at 85,531 a second on PostgreSQL and 44,334 on SQL Server (the steady rate on the database clock, median of three passes); one SQLite worker drained its backlog at 6,812.
- **Compared with rc.11.** `acta-verify compare` sets every scenario beside rc.11's run. All 221 scenario runs passed both times, and of the measured cells 8 read faster, 68 the same, and 18 slower, from one run each. PostgreSQL's drain on four workers read 20% slower; rerun back to back on 2026-11-16, rc.11's tree drained at 37,590 and 46,199 a second and an earlier rc.12 candidate's at 46,697 and 46,429. SQL Server's one-worker confirmation read 2,501 against rc.11's 5,000, since its confirmation at 5,000 missed and the rerun's held. The other slower cells were not rerun and stay inside their floors; the benchmark report names them.
- **useacta.net.** The homepage states 12,496 fully executed, durably completed jobs per second on four PostgreSQL workers. The benchmark report is a page of the site.

## 1.0.0-rc.11

Tagged 2026-11-14. rc.11 migrates a database instead of re-cutting it, answers every child wait with one outcome type, reads a job's input and variables from outside the job, shows each definition's performance in the dashboard, and runs on .NET 11. The schema changes by one migration on rc.10's baseline, the first a release candidate ships: an rc.10 database is migrated, not reprovisioned.

### What a consumer must change

**Apply the migration to every database an rc.10 build provisioned, before an rc.11 worker starts**: `<app> jobs migrate`, `{Provider}Migrations.ApplyAsync` or the provider's schema script applies `M20261112231452_index_lanes_by_namespace`, and `MigrateOnStartup` does in development ([migration ownership](./operator-guide.md#migration-ownership)). It adds one index and changes no row, and an rc.10 worker runs on against the migrated database, so the deploy can roll. A database from rc.9 or earlier is dropped and provisioned again, as before. 1.0.0 may still fold the release candidates' migrations into one baseline, which would ask that of every release-candidate database once more.

**Build a draft's definition as `CalendarDefinitionDocument` in a client generated from the OpenAPI document**: `definition` on the calendar draft save is that schema, where it was `CalendarDefinition`, which the calendar reads keep. It holds the same members and, at the root, `"$schema"`. Nothing on the wire changed, so a client generated from an earlier document keeps working.

**Call `ctx.GetVariableAsync<T>(name)` where a handler called `GetRequiredVariableAsync<T>(name)`**: a typed `Get` expects its value and throws when there is none, as `GetResultAsync<T>` and `GetChildResultAsync<T>` do, so the variable read takes the same form. It behaves as before, and `GetVariableOrDefaultAsync` is unchanged.

**Read every child's end as a `JobOutcome`**: `ChildJobOutcome` is gone. `WaitChildAsync` and `TryWaitChildAsync` take what `StartChildAsync` answered, `await ctx.WaitChildAsync(audit, ct)`, and answer the `JobOutcome` that `ExecuteChildAsync` and `IJobs.WaitAsync` answer, with the child's `JobRef` and `ThrowIfFailed()`. The members of `JoinAsync`, `ParallelAsync` and `MapAsync` and `ChildGroupException.Failed` are `JobOutcome` too, and `MapItemOutcome.ChildJobId` is gone: read `Outcome.JobId`. A job already waiting on a child resumes after the upgrade, since the names its waits are stored under are unchanged.

**Call `JoinAsync` where a handler called `WaitChildrenAsync` or `TryWaitChildrenAsync`**: they were `JoinAsync(children)` and `JoinAsync(children, timeout)` over child ids, and they are gone.

**Read `Succeeded` and `TimedOut` on a `JobOutcome`**: `IsSuccess` and `IsTimedOut` take the words every other outcome uses, and `IsFailed` is gone: `Status` says `Failed` or `Cancelled`.

### Additions

- `414-dashboard-sign-in`, a concept rung that puts the dashboard and the API behind the host's own cookie sign-in, with the host's three roles behind the four permission policies. It signs in as each role through the form on start and prints what the server answered.
- `acta-verify concepts` runs every concept rung, one at a time, and checks that each prints the lines `concepts/concept-runs.json` says show its idea. It runs before a release, not in CI.
- The dashboard's smoke suite scans the states it stages for accessibility: axe-core reads each one in the three themes with the WCAG 2.2 A and AA rules, and a violation fails the suite. Every screen has a state, and a screen without one fails the suite too. The scan finds what a machine can decide; `src/Acta.Dashboard/DESIGN.md` lists the manual pass a release still takes.
- `UseSqliteEphemeral()` starts Acta on a SQLite database held in the process's memory, with no connection string. The schema and the jobs are applied at start, and every job is lost when the host is disposed or the process ends.
- The dashboard's Ready and Oldest ready cards say which way their value is moving. An arrow takes the card's icon once the value has moved by ten or more, jobs or seconds, between two polls at least a minute apart, and the card's hint says how far and over how long, as `Down 1200 in 5 minutes`. The page compares the polls it already makes, over the last five minutes and for each namespace, and stores nothing.
- A definition's page in the dashboard shows how its executions perform. Over the last hour, day, week or month it gives how many ended in success and in failure, the failure rate, and the p50, p95 and p99 of their durations, as a histogram and as a trend across the window with a mark where the namespace's deployment version changed. `GET /definitions/{jobNamespace}/{jobName}/performance` answers the numbers, and `IDefinitions.GetPerformanceAsync` in code. They are computed from retained events on each read: no telemetry store, and nothing added to the execution path. The [operator guide](./operator-guide.md#http-api-and-dashboard) says what is counted.
- .NET 11 is a supported runtime. The packages target `net10.0` alone, and a `net11.0` application takes them as they are. CI runs the test suites on the .NET 11 runtime, and runs a job in a `net11.0` application the .NET 11 SDK builds from the packed packages. The release validation, the benchmark, and Native AOT stay on .NET 10; [compatibility and support](./compatibility-and-support.md) states each tier.
- `IJobs.RaiseSignalAsync(job, name, value, ct)` takes the token in fourth place, for the typed value and for a `JobPayload`. The actor stands between the value and the token, so a raise that records no actor had to name the token, `ct: ct`.
- `IJobs.GetVariableOrDefaultAsync<T>(job, name)` reads a job's variable from outside the job, as the type its handler stored, and answers default when the variable is not set or no job matches. A screen that showed how far a job had come read the variable through `ListCheckpointsAsync` and decoded the payload itself.
- `IJobs.GetInputAsync<T>(job)` reads a job's input, as enqueued or last amended, as its type through the serializer of its stored format. It throws when no job matches, when the job carries no input, and when this process registers the job with another input type. The untyped `GetInputAsync` answered the payload for the caller to decode.

### Fixes

- A calendar definition compiles the same on .NET 10 and .NET 11. .NET 11 reads hour 24 as midnight where .NET 10 refuses it, so a .NET 11 host took `24:00` as a window's start or a daily time and `T24:00:00` in an instant, and a .NET 10 host refused the definition it stored. Hour 24 is a window's end, written `24:00`, and nothing else on either. A `[Schedule]` bound written with hour 24 built on the .NET 11 SDK and was error `ACTA0129` on the .NET 10 SDK; it is that error on both.
- The published calendar schema checks the fields of an instant as it checks a time's and a date's. Its `instant` and `utcInstant` patterns took any two digits for the month, the day, the hour, the minute and the second, so the schema passed `2027-01-05T25:99:99Z`, which the server refuses by path. Nothing on the wire changed.
- The OpenAPI document refused a calendar draft the server takes. A definition kept in a file may name its JSON Schema in a root `"$schema"` member, which the server reads and does not store, and the document typed the draft's `definition` as `CalendarDefinition`, which declares no such member, so a client that checks its request against the document could not send the file as it stood. The draft's `definition` is `CalendarDefinitionDocument`: every member of a definition and, at the root alone, `$schema`. An operand written inline takes none, and a read answers the stored definition without it. A test holds one set of accepted definitions to the compiler, the published schema file, and the draft request.
- A client that OpenAPI Generator makes from the OpenAPI document held a type no operation uses, `EnqueueJobRequestNot`. rc.10 stated the enqueue's rule that `delaySeconds` and `nextRunAtUtc` are not both sent as a `not` over the two members, and that generator makes a model of every such schema. The document no longer carries the rule as a keyword: the `delaySeconds` description states it, and the server answers a request that sends both with a 400, as before. A validator that checks a request against the document now takes the pair the server refuses. Nothing on the wire changed.
- The public API baseline now records what a signature's types do not hold: each tuple element's name, each nullable reference, and a `notnull` or `class?` constraint. It printed `TryGetResultAsync<T>` as a `ValueTuple<Boolean, TResult>` and `GetResultAsync<T>` with no constraint, so renaming `Found`, making a result nullable, or dropping `notnull` moved no approved line. No signature changed; the baseline says more of each.
- A schedule in a zone that the host's data states with negative daylight time, which is Europe/Dublin on Ubuntu 26.04, fires as it does on any other host. There a cron stopped at the spring clock change with `schedule.evaluation-failed` and skipped the repeated hour in autumn, and a calendar placed a local time inside the skipped hour before the change, where it belongs at the instant time resumes. .NET 10 misreports the two hours for such a zone ([dotnet/runtime#120915](https://github.com/dotnet/runtime/issues/120915)), and the cron library misplaces the repeated hour's occurrences there even where the runtime answers right. Acta now computes such a zone in its equal with ordinary daylight time, the zone's present rule stated the other way round and kept only while it gives the zone's own clock from this year on, so a Dublin schedule fires when a London one does. The limitation rc.10 stated is replaced by a narrower one, and the correction is one file to delete once its tests pass without it.
- Two development starts that create a missing SQL Server database at the same moment no longer fail one of them. SQL Server answers the later of two `CREATE DATABASE` statements for one name with "A severe error occurred on the current command", where the start caught only "already exists". A start now creates the database under an application lock in `master`, so the next one waits and finds it made, with read-committed snapshot already on.
- An operator's pause and resume of a schedule are recorded at every recording level, as a job's are. On a definition that records failures only, they changed what runs and left no event.
- The dashboard's job timeline is drawn as the website draws its execution record: a soft round mark for each event, a hairline between two marks, plain attempt labels, and the event's code beside its time. The marks no longer carry rings, and the labels are no longer capitals.
- In the dashboard's lists a system job is told by its `sys.` prefix in the muted tone. The badge after the name sat at a different place on each row and was the first thing a narrow column cut off.
- The conformance reference described the result read as returning null before completion, which is the raw read alone. Its contract and guarantees state the three reads, none of which waits: with no result, or no job, the raw `GetResultAsync` answers null, the typed `TryGetResultAsync` answers not found, and the typed `GetResultAsync` throws, saying which it was.
- A job cancelled while its attempt ran, whose handler then threw, was still announced as retrying: `threw on attempt (3 of 10); the job retries in 0ms`. The job stayed cancelled, and no line said so. One now follows: `Job (process-report) (job_...) was cancelled, so its failed attempt leads to no retry.`
- A rejected restart, reschedule or schedule trigger in the dashboard said the status did not allow it, which is one cause of several. Each sentence names what can refuse its verb: a restart also the outstanding firing and the schedule, a purge the outstanding firing, a reschedule the retired definition and the suspended namespace, a schedule pause its end, a trigger what holds the schedule.
- Accessibility fixes in the dashboard, from a scan of its screens in the three themes. On a phone, or at 400% zoom, the Alerts, Schedules and Workers lists overlapped their labels and printed a value one letter per line; every cell of a stacked row now takes its card's whole width. A dropdown is named by its label and its value, and its list holds options only. A calendar version chip and a lineage child card are named by their own text, so a child's status is read out. Placeholder text and the timeline's event codes take the muted text colour; they fell below 4.5:1 in some themes. A link inside an action's message is underlined. The copy button beside a reference is a 24 px target, and a form field shows the same focus ring as every other control.
- A delay is rounded up to whole seconds from its exact length. `Backoff.ToString()` wrote a delay finer than a millisecond as a rounded fraction of a second, `0s` below 50 microseconds, so the expression read back retried at once or a second early; it now writes such a delay rounded up to the millisecond, which retries after the same seconds. A delay longer than 28 years lost its fraction of a second and was not rounded up, and one a tick past the largest whole-second delay was accepted. `Delayed` on an enqueue rounds by the same rule, and refuses a delay past that ceiling with `ArgumentOutOfRangeException` where it threw `OverflowException`.
- Two concept rungs had fallen behind the engine. `202-durable-step` selected a column `steps_view` no longer has and threw after printing its lines, in rc.10 too. `406-automatic-failure-alerts` waited 75 seconds for an alert that arrives one to two minutes after the failure, and usually reported none.
- On SQLite, the recovery pass's lane repair reads its own namespace's lanes where it read every namespace's. The repair walks a namespace's lanes in id order from a random id, and no index held them in that order: SQLite read down the primary key through all of them, inside the write transaction, and PostgreSQL and SQL Server chose between that and all of the namespace's lanes by name. The new index `ix_lanes_namespace` holds a namespace's lanes in id order on all three providers, and SQLite's walk reads it. Nothing was lost or delayed: a pass read more rows than it visited.
- A page of backlogged schedules no longer holds a namespace's admission. Under `CatchUpAll` a schedule that was still due after a pass kept its overdue occurrence as its next evaluation instant, and the due read pages by that instant, oldest first, 100 schedules a pass. A hundred backlogged schedules that kept admitting or dropping were therefore read again on every pass until their backlogs ended, and every other schedule of the namespace waited behind them, the system jobs' included. A schedule still due after a pass is now evaluated as of that pass, behind every schedule whose evaluation instant is earlier. `acta.schedule.due.age` reads accordingly: for a backlogged schedule it is the wait since its last pass, where it was the depth of the backlog, which `acta.schedule.lag` reports for each occurrence admitted.
- A `CatchUpAll` schedule is refused a cron step that does not advance. A cron in a zone that skipped a calendar day can answer the instant it was asked from, which the other misfire policies refuse as an evaluation error. `CatchUpAll` took the answer as its next occurrence, so the cursor stayed where it was and every pass decided the same occurrence again. Such a step is now `schedule.evaluation-failed` under `CatchUpAll` too, retried each minute.
- A schedule that drops occurrences at `MaxOutstanding` works through a backlog with no sleep between passes. An admission pass was followed at once only when it admitted a firing, so a pass that dropped an occurrence and left the next one due slept the 50 ms poll floor before the next, and a host decided a backlog at about twenty occurrences a second for each schedule. A pass that applied any decision and left more due is now followed at once. A backlog under `Drop` is therefore decided as fast as its passes run, and more of it is dropped while the roots it admitted first are still outstanding: the sleeps had given each of them time to settle. A pass that lost every decision to another host still backs off.
- `ActaTestHost.StartAsync` disposes the services it built when the start fails. A start that threw, from a bootstrap that could not reach its database or a deploy the catalog refused, returned no host to dispose, and its service provider was abandoned with whatever it had opened.
- Acta Verify no longer refuses a run because of the shell that launched it. Its clean-start check took every process whose command line names a run's DLL for another run's leftover, so a run started as `bash -lc "dotnet Acta.Verify.dll ..."` found its own shell and ran nothing. A command line counts only where the program it starts is dotnet, by its bare name or a path to it.
- `acta-verify cleanup --yes` holds back for a run started as `dotnet Acta.Verify.dll`. It looked for another run by process image alone, and that run's image is `dotnet`, so it removed the containers and databases of a run in progress. It reads the command lines the clean-start check reads.
- ACTA0105 on a malformed rate limit shows how an interval is written: one every four seconds is `"15/m"`. A rate is a count per second, minute or hour, and the message gave the grammar but not the conversion.
- A list's name column in the dashboard keeps twelve characters in any font. With a font wider than Segoe UI, as on a Linux desktop, the definitions list at 1280 px squeezed every name to nothing; the name now ends in an ellipsis, and a table that still does not fit scrolls sideways.

### Dependencies

- The packages build against the current patches: `Microsoft.Extensions.*` and `Microsoft.Data.Sqlite` 10.0.15, `Microsoft.Data.SqlClient` 7.1.2, and `StackExchange.Redis` 3.4.35. Each is a floor with no upper bound, so a host that pins one of them lower raises its pin.
- The `System.Security.Cryptography.Pkcs` pin is gone, because `Microsoft.Data.SqlClient` 7.1.2 requires a safe version itself.

### Evidence

The engine was certified with the Acta Verify release suite on PostgreSQL, SQL Server, and SQLite, reported in [`docs/reference/benchmark.md`](./reference/benchmark.md) and on [useacta.net/benchmark](https://useacta.net/benchmark), in one run in which no cell was rerun to pass. The run's commit is `1bb9ec4e0`. The commits after it change how `acta-verify compare` matches a runtime, with its test and README; the dashboard's floor for a list's name column, which the release run does not exercise; and documentation and the site, so the evidence stands for the tag.
- **Result.** Every correctness, fault, and chaos scenario passed on every database, every trial's ledger passed the certification checks, and every performance floor held in the run.
- **Chaos certification.** On the shipped lease timings, 1,000,000 jobs on PostgreSQL and on SQL Server with a worker killed every 5 s: 72 busy kills reclaimed on PostgreSQL and 81 on SQL Server. SQLite passed at 10,000 jobs, with 40 busy kills reclaimed.
- **Throughput.** Four PostgreSQL workers polling held 15,000/s offered in three 30 s passes; the 120 s confirmation at 15,000 missed its p99 target, 2.5 s against 2.0 s, and the one at 12,500 held, completing 12,512 fully executed, durably completed jobs per second with p99 1.0 s. One worker, woken in process, completed 7,500 a second with p99 50 ms. SQL Server held 5,000 a second on four workers (4,986, p99 946 ms) and on one (5,000, p99 714 ms); SQLite held 250 on one, with p99 102 ms.
- **Drain.** Eight workers drained a backlog of 1,000,000 jobs at 81,391 a second on PostgreSQL and 46,656 on SQL Server (the steady rate on the database clock, median of three passes); one SQLite worker drained its backlog at 7,231.
- **Compared with rc.10.** `acta-verify compare` sets every scenario beside rc.10's run, on .NET 10.0.15 against 10.0.14 with the same container images. All 221 scenario runs passed both times, and of the measured cells 21 read faster, 57 the same, and 16 slower, from one run each. PostgreSQL's four-worker confirmation sits at this machine's edge: rerun back to back the same morning, rc.10's tree held 15,000 once and 12,500 once, and rc.11's held 12,500 twice. The other slower cells were not rerun and stay inside their floors; the benchmark report names them.
- **useacta.net.** The homepage states 12,512 fully executed, durably completed jobs per second on four PostgreSQL workers. The benchmark report is a page of the site.

## 1.0.0-rc.10

Tagged 2026-11-12. rc.10 widens a job's counters to 64 bits, removes the columns and codes that carried no information, decides a schedule any distance behind, records operator actions at every level, and gives the typed result read a form that returns the result and a form that says whether one exists. The schema changes: reprovision, as every pre-1.0 release asks.

### What a consumer must change

**Drop and reprovision every database an rc.9 build provisioned**: the baseline is re-cut, and nothing translates it.

**Hold an execution number or a version in a `long`**: `JobContext.ExecutionNumber`, every execution number and version a response answers, every version a control verb takes, `expectedVersion` among them, and every calendar version a read or a preview takes are 64-bit, and the OpenAPI document declares them `int64`. A job row's execution number and version and an event's execution number are `bigint` on PostgreSQL and SQL Server, in the tables and in `jobs_view` and `events_view`, so a long-lived job no longer wears them out.

**Write an interval schedule in days or less**: `"P1M"` and `"P1Y"` were read as 30 and 365 days, and are now a build error (ACTA0122). Write `"P30D"` for thirty days, or a cron for a calendar month or year.

**Call `ResetStateAsync` as a handler's last action, not in a `finally` or `catch` around a wait or sleep**: there it deleted the checkpoint the job was suspending on, and it now throws once a wait or sleep has suspended the attempt.

**Catch `StepFailedException` around a step whose result may be too large**: `RunStepAsync` threw `PayloadTooLargeException` for a result over `MaxInlinePayloadBytes` and `InvalidOperationException` for a null one, and now throws `StepFailedException` for both.

**Stop reading `schedules.misfire_grace_seconds`**: the column is gone. Every row held the same sixty seconds, which is the engine's own constant now, so a query that named the column drops it.

**Read a step's failure from its status**: `steps.failure_code`, the `failure` and `failure_code` columns of `steps_view`, `StepFailureCode`, and `StepFailedException.LastReasonCode` with its constructor argument are gone. `Failed` always means the body threw and `Interrupted` always means the step was re-entered before it completed, so the code restated the status. `failure_message` and `LastReasonMessage` keep the reason.

**Read whether the engine or a handler raised an alert from its kind**: `alerts.alert_origin_code`, the `alert_origin` and `alert_origin_code` columns of `alerts_view`, `AlertOriginCode`, and the `origin` field of the alert responses are gone. The kind `manual` is a handler's alert and every other kind is the engine's, so the origin restated the kind.

**Stop reading or filtering on a schedule's origin**: `schedules.schedule_origin_code`, the `schedule_origin` and `schedule_origin_code` columns of `schedules_view`, `ScheduleOriginCode`, the `origin` field of the schedule responses, and the `origin` filter of the schedule list (`ListSchedulesQuery.Origin` and `origin` on `GET /schedules`) are gone. Every schedule comes from a `[Schedule]` declaration, so the origin was always `definition`.

**Read a result that may not exist with `TryGetResultAsync`**: `GetResultAsync<int>` answered `0` for a job with no result and for a job whose result is zero, and a read of a reference type answered null. `GetResultAsync<T>` now returns the stored result as `T`, never null, and throws `InvalidOperationException`, naming the job and its status, when the job has stored none or no job matches the lookup, where it answered null for both; `TryGetResultAsync<T>` answers `(bool Found, T? Value)`, not found in both cases. `GetResultAsync<T>` takes a non-nullable `T`. The same pair is on a handle (`handle.GetResultAsync<T>()` and `handle.TryGetResultAsync<T>()`, and both without the type argument on a `JobHandle<T>`) and in a handler (`ctx.GetChildResultAsync<T>(childId)` and `ctx.TryGetChildResultAsync<T>(childId)`). A caller that tested a read for null calls the Try form, `await jobs.TryGetResultAsync<T>(job) is (true, var value)`, and a caller that expects the result drops its `!`. Neither read waits. The untyped `jobs.GetResultAsync(job)`, which answers the stored payload, is unchanged. An implementation of `IJobs`, a test double for instance, implements `TryGetResultAsync<TResult>` where it implemented `GetResultAsync<TResult>`.

**Give a `RunWithLockAsync` action a token parameter**: the action is `Func<CancellationToken, Task>` or `Func<CancellationToken, Task<TResult>>`, as a step's body is, so `() => ...` becomes `token => ...`. The token is cancelled with the call's own `ct` and with the attempt, which also ends when the lock's hold may have lapsed; an action that passes it on stops then.

**Write a `business-day` calendar's period as `period`**: `{"kind":"business-day","select":"last","period":"month","time":"16:00"}`, where the member was `of`. `of` now names one thing in a calendar definition, the operands of a `union` or an `intersection`, and the OpenAPI document types it as a list of definitions; a `business-day` definition that still says `of` is refused with `$.of: not a property of this kind.` and `$.period: required.`

**Read `jobs_view` by column name, or move one position**: `lane_name` follows `concurrency_key`, with the job's other keys, where it was the last column. A reader that takes columns by name sees no change.

**Read who performed an operator action from `events.actor`, not from `details`**: an operator verb's event names its operator in the `actor` column, which `events_view` shows beside `event_message` and an event over HTTP carries as `actor`, and `ListEventsItem` gains `Actor` after `Message`. The `actor` fact of `details` no longer exists: `details` holds only machine-readable facts, so a verb whose only fact was its operator now writes no details. A handler's state reset names its job's id as the actor, as its details did. A reader that takes `events_view` by position moves the columns after `event_message` by one, and the CLI's event listing prints the actor on a line of its own.

**Catch `EnqueueRejectedException` for a child whose parent is gone**: an enqueue that names a `ParentJobId` of a job that does not exist or has finished threw the database provider's own exception, and now throws `EnqueueRejectedException` with the reason `ParentUnavailable`, as every other refused enqueue does. The HTTP enqueue takes no parent, so its answers are unchanged, and a direct call of `enqueue_job` is refused with a message that starts `ACTA:ENQ_PARENT_UNAVAILABLE:`. A child a handler starts after its attempt lost the job still throws `ExecutionFencedException`.

**Read `lastTickAtUtc` on an outbox source, not `lastTickSummary`**: `ListOutboxSourcesItem.LastTickSummary`, a line of text built for display, is `LastTickAtUtc`, the instant the relay last finished a successful pass, and `GET /outbox/sources` answers `lastTickAtUtc`. `Backlog` and `QuarantineTotal` are the figures an operator acts on and stay. The pass's own counts remain in the `sys.outbox` job's `outbox-status` variable, which no longer carries `quarantined`: it was zero in every stored summary, because a pass that quarantines a row fails and stores none.

**Recreate the outbox table, or rename five of its columns**: `job_namespace` is `namespace_name`, `lane` is `lane_name`, `priority_code` is `job_priority_code`, `status_code` is `outbox_status_code`, and `last_error` is `failure_message`, so the table names its columns as every Acta table does. Drop it and create it again from the provider's `CreateOutboxScript`, since `ApplyOutboxAsync` leaves an existing table as it is, or rename the columns in place, and change any SQL of your own that reads the table, such as a cleanup job or a monitoring query. Staging through `AddToActaOutboxAsync` needs no change, and no constraint or index is renamed.

**Rename `StepExhaustedException` to `StepFailedException`, and `StepStatusCode.Exhausted` to `Failed`**: a step has no retry budget of its own to exhaust, since an ordinary step that throws fails its job's attempt and the job's `MaxAttempts` and `Backoff` decide what follows. An at-most-once step whose body threw is therefore `failed`, and left uncaught its exception still ends the job at once. The stored id is unchanged (200), the code reads `failed` in `steps_view`, over HTTP, and in the CLI, and the `acta.steps` metric counts it under `outcome=failed` with every other body that threw, where it had its own `exhausted`.

**Rename `EventCode.JobDefinitionRetired` and `EventCode.JobDefinitionOverridesUpdated`**: they are `DefinitionRetired` and `DefinitionOverridesUpdated`, as their codes `definition.retired` and `definition.overrides-updated` already read. The codes and their ids are unchanged, so nothing stored or sent over HTTP changes.

**Pass a namespace by the name `jobNamespace`**: the parameter is `jobNamespace` on `INamespaces.GetAsync`, `SuspendAsync`, `ResumeAsync`, and `UpdateAsync`, on `IActaBuilder.Run` and `Reference`, and on `TagTarget.ForNamespace`, `JobEnqueueOptionsBuilder.JobNamespace`, and `WorkerWakeupChannel.WorkerNamespace`, where it was `namespaceName`. Only a call that names the argument changes: `j.Run<BillingJobs>(namespaceName: "billing")` becomes `j.Run<BillingJobs>(jobNamespace: "billing")`.

**Await `IDefinitions.GetInputTemplateAsync`**: `GetInputTemplate` was the one facade member that answered without a task. It is `GetInputTemplateAsync`, returns a `ValueTask`, and takes a cancellation token, as every other member does. It still reads only the in-process manifest. Its route, `GET /definitions/{jobNamespace}/{jobName}/input-template`, is mapped as every other read is, so the OpenAPI document declares a 503 for it too.

**Call `TryWaitChildrenAsync` for a bounded group wait**: the `WaitChildrenAsync(childJobIds, timeout)` overload is gone. It was the same call under a second name, and it answered a different type than the unbounded `WaitChildrenAsync` beside it.

**Read a bounded child wait's `ChildJobOutcome`**: `TryWaitChildAsync` answers the `ChildJobOutcome` every other child wait answers, and `ChildWaitOutcome` is gone. `result.TimedOut` reads as before, `result.Completed` is `!result.TimedOut`, and `result.Outcome!.Status` is `result.Status`. On a timeout `Status` is `Cancelled`, the status Acta drove the child to, so branch on `TimedOut` first, as with a group wait.

**Read `ChildrenWaitOutcome` from the unbounded `JoinAsync`**: both `JoinAsync` overloads answer `ChildrenWaitOutcome`, and `JoinOutcome` is gone. `Children`, `Succeeded`, `Failed`, and `ThrowIfAnyFailed` read as before, and `TimedOut` is always false on an unbounded join. Code that names the type changes, and so does code that built, deconstructed, or copied a `JoinOutcome` or read one back as a job result: only the framework builds a `ChildrenWaitOutcome`, so a handler that wants to return its children's outcomes returns a shape of its own.

**Drop the `schema` argument from SQLite's `AddToActaOutboxAsync`**: SQLite has no schema to name, the create script never took one, and the relay reads the table from `main`, so a row staged under any other name was never relayed. Staging now names `main` itself, so a temporary table of the same name cannot take the row.

**Write a backoff's jitter with `~`**: `"1m..8h x2 ~10%"`. The spellings `±10%` and `+-10%` are refused, in a `[Job]` at build time (ACTA0105) and in a definition override at the call, and `Backoff.ToString()` writes `~`. One spelling that every keyboard and every shell can type is the one that stays.

**Read a stale calendar archive as a version conflict**: `ICalendars.ArchiveAsync` with an `expectedCurrentVersion` that is no longer current answers `VersionConflict`, as a draft and a publication do. It answered `Rejected`, which is also the answer while a live schedule binds the family, so a caller could not tell whether to read again or to unbind. Over HTTP the 409 carries `version-conflict`, and the dashboard says the calendar changed where it said that zero live schedules still bind it.

**Query two metrics by their new names**: `acta.duration` is `acta.executions.duration`, beside `acta.executions`, and `acta.alert.projection.skips` is `acta.alerts.projection.skips`, beside `acta.alerts.lag`. A dashboard or an alert rule that names either follows.

**Expect 422 from a preview that cannot be evaluated**: `GET /calendars/{jobNamespace}/{calendarName}/preview` and `GET /schedules/{jobNamespace}/{jobName}/{scheduleName}/preview` answered 500 for a calendar or an expression that cannot be evaluated, such as one whose excluded dates close it. They answer a 422 problem whose detail says why, and `PreviewAsync` throws `ScheduleEvaluationException`, which is an `InvalidOperationException` as before.

### Additions

- **A handler starts a child by its generated call.** `ctx.StartChildAsync("ship", ShippingJobs.Ship(order), ct)` and `ctx.ExecuteChildAsync("ship", ShippingJobs.Ship(order), ct)` take the call `IJobs` takes: the child is the job the call names, so nothing is inferred from the input's type and two jobs may share one, and a call of a job with a result answers `JobOutcome<TResult>` with the result type inferred. Every shape the input-typed forms have exists for a call: with `configure`, with `ct` in the next position, and bounded by a timeout.

- **A calendar definition has a published schema and a stated contract.** `docs/reference/calendar-definition.schema.json`, served at `https://useacta.net/schemas/calendar-definition-v1.json`, is a strict JSON Schema of the format, one shape per kind, and a test holds it to the compiler over one set of definitions. A definition kept in a file may name it in a root `"$schema"` member for an editor; the member is not stored and changes no hash. The scheduling guide states what version 1 promises: a definition a 1.0 build takes computes the same calendar in every 1.x release.
- **The dashboard is rebuilt around its detail pages.** A page leads with the status, the current problem, and the next action, and keeps the rest in named sections that open when needed; a job's page carries what the Explain panel showed, and its lineage is explored in place. The light, dark, and paper themes share one layout. `MapActa`, the routes, and the HTTP API are unchanged.
- **A handle is rebuilt with its result type.** `jobs.GetHandleAsync<Receipt>(jobRef)` answers the `JobHandle<Receipt>` a generated call's enqueue answers, so a process that holds only the ref waits and reads the result without naming the type at each call.
- **Every line of an attempt carries the job's public ref.** The per-attempt log scope stamps `ActaJobRef` beside `ActaJobId`, on Acta's lines and the handler's own, so a line found in the logs opens the job in the dashboard or the API by the ref it carries, with no lookup of the internal id.

### Fixes

- A deploy that changed only a schedule's expiry left a schedule parked behind a busy permanent job or at its `MaxOutstanding` asleep: the new `ExpireAfter` and `ExpireAction` were stored, and nothing evaluated the schedule again until a settlement or an operator woke it, so a `Pause` expiry added because work was stuck did not pause it. A deploy that changes a parked schedule's expiry now wakes it as one that changes its capacity does, with the cursor and an operator's pause left alone.
- A `[Job]` whose input or result type is internal, or holds an internal type as a type argument or an array element, passed the generator and then failed to compile in the generated manifest (CS0050, CS0051): the job's call factory was always public. A job with such a type gets an internal factory, and an internal argument record when it takes several parameters; every job whose contract is public keeps its public factory.
- On SQL Server with READ_COMMITTED_SNAPSHOT off, the read an admitter makes between passes, for its namespace's earliest wake, joined its tables with no seek hint, so a plan compiled on small tables could scan, wait on another namespace's deploy, and deadlock with it. It seeks by key now, as the read of the due schedules does.
- A calendar definition took a weekday written as a number (`"1"`), with spaces around it, or as a comma-separated list (`"Monday,Tuesday"`), and read each as some day or as none. A weekday is one English name, case ignored, and anything else is refused by its path.
- A bounded wait for a group of children, `TryWaitChildrenAsync`, a bounded `JoinAsync`, `ParallelAsync` and `MapAsync`, stored its timeout as written, where a single child's bound rounds up to whole seconds as documented: one millisecond stayed one millisecond and could be spent before the first child was waited on, which timed the group out and cancelled its children. A group's bound now rounds up to whole seconds too; a deadline already stored is read as it was stored.
- On PostgreSQL, a batch enqueue that named a tenant could store its jobs with no tenant and still answer Inserted: the batch judged the definition's tenant requirement in one statement and assigned the tenant in a later one, and a deploy that turned the requirement to Forbidden between the two made the later statement drop the name. A batch that passed the check now keeps the tenant it named. The single enqueue, SQL Server and SQLite were not affected.
- A handler that reset its state at the instant a signal was raised to its job, or a child of it landed, could deadlock with that write on PostgreSQL and SQL Server: the reset holds the job's row and then deletes its checkpoints, and the raise holds the checkpoint and then wants the job's row. The reset now passes a checkpoint another transaction holds, which keeps what that transaction writes, as if the raise had come after the reset.
- On SQL Server with READ_COMMITTED_SNAPSHOT off, resolving a job's alerts, purging a job, and retention's job sweep could each deadlock with a deduplicated raise that moves an alert to its own job, or with one another: each found the job's alerts through an index and held that key while it waited for the row. Each now reads the alert ids in one statement and the rows in the next.
- On SQL Server, crash recovery, a calendar publication, the events listing, a completion that wakes a parent or a slot's schedules, and an enqueue under a parent joined tables by key with no seek hint, so a plan compiled on small tables could scan and wait on another namespace's open work, and a publication could deadlock with another namespace's deploy. Each join now seeks.
- Two enqueue batches that each created the same new lane name in the same two namespaces could deadlock on the lanes' unique index. A batch now inserts its new lanes in namespace and name order.
- An `at-opening` source over an availability that never closes, such as a week open on every day, answered an opening about three years out that nothing opened at, and through a `union` one a month before it. It is now an evaluation error that says the availability stays open.
- A weekly rule with an empty `windows` list compiled, opened nothing, and failed at evaluation with a message about exclusions. A draft with one is refused by its path; a date override still closes its date with an empty list.
- A `[Job]` in a generic type, an instance `[Job]` on a struct, and a `protected` or `private protected` `[Job]`, or one in a `protected` nested type, passed the generator and failed to compile inside the generated manifest. Each is ACTA0103 at the handler now.
- A `jobs` read verb given no target could hang on a clipboard tool that never closed its output; the read is bounded with the ten-second wait now.
- A deploy that brought a retired definition back, because the build declares it again, did not check its schedules' calendars with the rest. A calendar archived while the definition was retired then failed the deploy during registration with one schedule's error, where the calendar check lists every schedule and what its calendar lacks before anything is written. A returning definition's calendars are checked with the others.
- On SQL Server, two definition overrides updates in different namespaces could deadlock, and one failed as the victim: the update that carries a rate override to the definitions sharing its meter read every definition row under update locks before filtering by namespace, and waited on another namespace's row that its own update held. It now seeks its own namespace's rows.
- On SQL Server, a definition overrides update read every job row under update locks to find the definition's permanent job, so it waited on any other namespace's open work. It now seeks the definition's permanent job.
- On SQL Server with READ_COMMITTED_SNAPSHOT off, a job purge, the jobs listing, and the events listing read every row of `events`, `lanes`, or `workers` respectively, so each waited on another namespace's open transaction. Each now reads only the rows it joins.
- On SQL Server, retiring a definition read every schedule row under update locks, so it waited on any other namespace's open work. It now seeks the definition's schedules. With READ_COMMITTED_SNAPSHOT off, a schedule's trigger, pause, and resume, and the definitions listing, likewise waited on another namespace's open work; they now read only their own rows.
- On SQL Server, the worker heartbeat renewed its concurrency slots and named locks by reading every row of `locks` under update locks, so it waited on another namespace's open work. It now seeks the locks it holds.
- On SQL Server, the crash-recovery pass applied the firing failure policy by reading every schedule row under update locks, so it waited on another namespace's open work. It now seeks the definition's schedules, and a recurring job's completion, which runs the same update, seeks them too.
- On SQL Server, the retention sweep deleted an expired job's tags by reading every job tag under update locks. It now seeks each job's tags.
- On SQL Server with READ_COMMITTED_SNAPSHOT off, alert delivery, a job lookup by deduplication key, a schedule read, the tags listing, and the calendar reads (a calendar, one of its versions, the listing, an archive, and the published calendars that admission and deploy load) each read other namespaces' rows and waited on their open transactions. Each now seeks its own namespace's rows. The overview now reads its alert and worker counts without locks, as it already read its job and schedule counts.
- A calendar listing counts a shared calendar's dependents as that calendar's dependents list reads them, skipping a schedule another transaction holds.
- A `[Job]` method with a `ref`, `out`, `in`, or `ref readonly` parameter passed the generator, which calls the handler with by-value arguments, so a by-value overload of the same name ran in its place and its result was stored as the job's. A second `CancellationToken` likewise passed, and the call supplied one token. Each is now ACTA0103, and a second `JobContext` names itself rather than reporting a parameter order.
- On PostgreSQL, the crash-recovery pass could read a stuck job's lanes through `ix_jobs_state_lane_member`, every live laned row, when the table's statistics priced it the same as `ix_jobs_state_worker_inflight`. It now reads them through the in-flight index alone.
- A `RunWithLockAsync` action or a concurrency-limited handler could run while another attempt held the same lock. A hold whose acquire was answered late was trusted for a full lease, though its lease had started at the request, and when one worker process ran a stale and a current hold on one key, the heartbeat's renewal of the current hold kept both attempts running. Each hold now has its own deadline from its acquire's request, an action whose hold is already past it does not start, and the heartbeat matches a renewed hold by its token.
- A cancel's descendant walk could cancel a child the job started after a restart. The walk runs after the cancel commits and repeats after a database error, so a restart and a new execution could come in between, and the walk cancelled whatever children the job had by then. Each cancel in a walk now lands only while the walked job is still Cancelled, and the walk ends at the first that finds it restarted.
- On PostgreSQL, a batch enqueue that waited on a lane or a parent while one of its namespaces was suspended committed the other rows and then threw, so a retry without deduplication keys enqueued those rows twice: the staging dropped the rows of a namespace whose status changed after the batch's check. A batch that passed the check now lands whole.
- On PostgreSQL and SQL Server, a batch enqueue naming a tenant that was suspended or resumed at the same moment could store its jobs without that tenant, or with the parent's: the tenant was resolved only while Active, a statement apart from its check. A named tenant now resolves by name, the checks judge the tenant it resolved to, and a child takes its parent's tenant only when it names none.
- A schedule with `ExpireAction = Pause`, parked as `waiting-for-capacity` on an occurrence that had not aged past its expiry yet, had no wake of its own, so while the slot stayed busy the occurrence never expired and the schedule never paused. It now wakes when the waiting occurrence expires and pauses then. A `Discard` expiry still decides the aged occurrences as one range when the slot frees.
- A schedule more than a million occurrences behind stopped for good: the evaluation gave up, kept the cursor, and gave up again on every pass, so a cron with seconds left unevaluated for twelve days, or the five-second `sys.outbox` schedule after fifty-eight days of a stopped environment, a suspended namespace, or a pause, never fired again. A backlog is now searched instead of walked past its first thousand occurrences, so its depth no longer matters, and a cron whose zone skipped a calendar day is refused as an evaluation error at once instead of after a million steps.
- A schedule whose expression kind or misfire strategy a newer build stored stopped every older worker's admission pass for its whole namespace, and one whose status it could not read was put to sleep by it. A schedule that holds a code the build does not know (status, kind, strategy, full behavior, expire action) is now left out of that build's due list and wake horizon: its admitter leaves the row alone and every other schedule in the namespace keeps firing. After a rollback, `jobs deploy --force` from the older build puts its own declaration back. A calendar publication from the older build leaves such a schedule as it is too, where it used to retime it.
- Retention's job sweep read a fixed stretch of the whole jobs table each hour, whatever namespace the rows belonged to, so on a large table an expired job waited hours or days for the walk to reach it, and under a steady high load the walk never caught up. Each namespace now walks only its own jobs, starting at the newest one old enough to have expired, and a pass that deleted jobs and has more to walk runs again at once.
- On PostgreSQL a child enqueued from outside its parent's handler while the parent was being cancelled could be stored under the cancelled parent after the cancel had walked its children, and then ran. The enqueue now reads the parent again once it holds its row, and is refused.
- A job enqueued through the SQL `enqueue_job` routine with a key the API refuses, such as one holding a space, could not be claimed: the claim failed on reading its key, and with it every job claimed beside it, and reading or listing the job threw; one with such a concurrency key was put back every few seconds and never ran. A stored key is now taken as stored by the claim, the concurrency slot, and the reads. The routine also stored a priority that is not a band, which no claim ever reads, and an empty or blank key, which every later enqueue then shared; it now refuses both, and a definition's priority, deadline behavior, and alert profile overrides are held to their members as well.
- Retention deleted a finished job whatever its alerts said, so an alert outlived its job: an undelivered one then named a job nobody could open, and a manual purge and retention disagreed about which rows a job owns. Retention now keeps a job while one of its alerts is undelivered and deletes its settled alerts with it.
- A failure event whose job was gone left a skip record that no pass could ever clear, and that record held the event retention floor at it for good. Such an event is now passed with no record, and a record already stored for one is dropped by the next pass.
- Two fan-out groups could start one child between them. A group's children were named `{group}-{item}`, so group `ship` with branch `eu-west` and group `ship-eu` with branch `west` both asked for `ship-eu-west`, as did a child named so by hand, and the second start deduplicated onto the first. A group's children are now keyed `{group}/{item}`, which no name can spell.
- A worker's declared namespace description was refused past 256 characters, half of what the column and the namespace update accept. The build now takes the same 512.
- One alert endpoint that never answered held every other channel: a send had no limit, and a pass sends its alerts one after another, so the alerts behind a hung webhook waited until the pass timed out, on every pass. A send now has ten seconds, enforced on the wait as well as through its token, which is cancelled at the limit whether or not the send has returned its task, a channel that misses it is not asked again in that pass, and a pass that has spent thirty seconds leaves the rest for the next one.
- A deploy that dropped a schedule left no event, and one that changed a schedule's timing recorded it only at `Audit`, so on a quiet definition a schedule could stop or move with nothing to show which release did it. A dropped schedule now records `schedule.orphaned`, and a retimed one, or one a deploy declares again, records `schedule.retimed`, each at every recording level.
- A worker marked dead through a database outage came back to `Active` on its next heartbeat with no event, so its timeline ended at `worker.died` while it went on running jobs. The heartbeat that revives it now records `worker.started`.
- A deploy cleared the owner team or description an operator had set on a namespace whenever the build did not declare one, so the edit lasted until the next release. A value the build declares is still rewritten by every deploy; one it does not declare is now left as the operator set it.
- An exception that is never retried (`NotSupportedException`, `NotImplementedException`, an uncaught `StepFailedException`, a handler DI cannot build) stopped a permanent job for good: its slot landed Failed and every later occurrence was held until an operator restarted it, the sys jobs included. The firing now fails at once and the job returns to Idle for its next occurrence, as a spent budget does and as the developer guide already said; `FiringFailurePolicy` applies as for any firing that fails for good. A handler's own `FailAsync` still stops the job.
- A firing that failed for good after its definition was retired still applied `FiringFailurePolicy = PauseScheduling`, pausing the retired definition's schedules. The pause outlived the retire: a redeploy brought the schedules back paused, and they never fired until someone resumed them. The policy now leaves a retired definition alone.
- What changes a schedule's standing left no event on a job recorded below `Audit`: the firing failure policy's pause, an expiry's pause, a timed pause that ends, and a manual trigger. Every sys job records at `Failures`, so the engine could stop one's schedule without a trace. Each is now written at every recording level; an admission and a skipped range are per-occurrence decisions and stay at `Audit`.
- A result that could not be recorded ran its body again. A handler, or an ordinary step, that finished and returned null, a value that would not serialize, or, for a step, a value over `MaxInlinePayloadBytes`, failed the attempt as any exception does, so the retry ran the finished body a second time. Such a step now throws `StepFailedException`, which a handler can catch to compensate and which fails the job for good when uncaught; such a handler result fails the job for good. Either way the budget is untouched. An operator restart runs an ordinary step again and finds an at-most-once one interrupted. An oversized handler result is still dropped with the job succeeding.
- A control verb left no event on a job recorded below `Audit`: a pause, resume, restart, reschedule, priority change, input update or cancel changed what ran and nothing said who did it or why. Each now writes its event at every recording level. A cancel that reaches a job from an ancestor, by the ancestor's own cancel or by a child wait that timed out, and a raised signal are still recorded only at `Audit`.
- A suspended job was woken by any signal raised to it, and a parent by any of its children landing, whether or not that was what it waited on: it ran, found its wait unsatisfied, and suspended again, so a parent joining N children ran about N times. Only the signal or child a job waits on releases it now; anything else is recorded for the wait that will read it.
- A parent that had already finished never learned what its child did afterwards. A child that landed later, or that an operator restarted or cancelled, left the old outcome (or none) on the parent, and a restart of the parent replayed its wait against that stale outcome. A child's outcome is now recorded on its parent whatever the parent's status; a finished parent is not woken by it.
- A schedule descriptor built by hand could deploy and then never fire: a kind, misfire strategy, full behavior, or expire action outside its family is stored as a code no admission pass lists, an interval that does not parse threw a bare error during registration, and a zone was checked only on a cron although a schedule held to an availability calendar reads it too. The deploy now refuses each of these before it writes anything, naming the job and the schedule. Generated manifests were never affected.
- SQL Server: a manual trigger of a per-occurrence schedule by an operator whose name holds a character outside ASCII stored an event whose details were not valid UTF-8, in a database with the usual Latin collation, and reading that event failed. The details are stored as UTF-8 now.
- A schedule whose next occurrence cannot be computed (an unknown time zone, a calendar this build cannot read, a calendar that throws) stopped admitting with only a worker log line to say why. It now also writes one `schedule.evaluation-failed` event when the failure starts, with the error as its message, at every recording level, and the schedule's page in the dashboard shows it. A schedule in error stays in error while its source still fails, whatever its job is doing.
- A handler that ignored its cancellation token after its execution timeout held its job, its concurrency slot, and its locks with nothing said. It still holds them until it returns, since the body they guard is still running, but the worker now logs an error naming the job once the handler has run more than half a lease past its timeout. Known limitations says what that costs and how a restart frees the job.
- SQL Server: a job list filtered by lane across every namespace waited on an application's open laned enqueue into a new lane once `lanes` was large enough for the engine to lock pages for a scan. The lane probe takes row locks now and skips the uncommitted lane, as the list always promised.
- Under `Skip`, a timed schedule pause that ended while its permanent job was busy or unavailable, or while the schedule was full, could still fire an occurrence from inside the pause: the pass that ended the pause parked the schedule, and when the job freed within the minute of grace, the next pass saw an active schedule with an occurrence less than a minute old. The pause's window is now skipped at the pass that ends the pause, whatever the job or the schedule can take. The same held for a cursor that a changed calendar moved into the pause's window at that pass, and the pause now stays until the pass that decides it.
- A failed `sys.outbox`, `sys.alerts`, or `sys.retention` pass retried on a job's default curve, one minute doubling to a day, so after a few failures in a row the relay's five-second pickup, alert delivery, and retention waited minutes to hours behind one failed pass. The three jobs now retry after fifteen seconds, doubling to a minute, so three failures in a row, which raise the critical alert, come within a minute where they took three.
- A `union` availability calendar with an always-open week among its operands threw on every evaluation, preview, and deploy: it followed the week's touching windows until the date passed year 9999. A union now follows touching windows as far ahead as a weekly calendar scans, so a run that ends is answered whole, and up to a month back.

### Evidence

The engine was certified with the Acta Verify release suite on PostgreSQL, SQL Server, and SQLite, reported in [`docs/reference/benchmark.md`](./reference/benchmark.md) and on [useacta.net/benchmark](https://useacta.net/benchmark), in one run with no rerun. The run's commit, `d20e7c77e`, had its commit messages reworded afterwards, which changes its hash and no file: its tree, `9e26a491cc435c700c72939852f3c75c2e718784`, is the tree of the commit "Name 1.0.0-rc.10 in the prose" at the tag. The commits after it change documentation, the site, two queries of the at-most-once lab, which read a column this release dropped, test code (the connection timeout of the conformance suites' hosts, one skipped case, and two waits that no longer depend on the runner's speed), and the CI workflow, so the evidence stands for the tag.
- **Result.** Every correctness, fault, and chaos scenario passed on every database, every trial's ledger passed the certification checks, and every performance floor held in the run.
- **Chaos certification.** On the shipped lease timings, 1,000,000 jobs on PostgreSQL and on SQL Server with a worker killed every 5 s: 84 busy kills reclaimed on PostgreSQL and 81 on SQL Server. SQLite passed at 10,000 jobs, with 35 busy kills reclaimed.
- **Throughput.** Four PostgreSQL workers polling held 15,000/s offered in three 30 s passes and the 120 s confirmation, completing 14,857 fully executed, durably completed jobs per second with p99 1.6 s. One worker, woken in process, completed 7,500 a second with p99 61 ms. SQL Server held 5,000 a second on four workers (5,001, p99 931 ms) and on one (4,999); SQLite held 250 on one, with p99 109 ms.
- **Drain.** Eight workers drained a backlog of 1,000,000 jobs at 83,966 a second on PostgreSQL and 50,774 on SQL Server (the steady rate on the database clock, median of three passes); one SQLite worker drained its backlog at 8,290.
- **Compared with rc.9.** `acta-verify compare` sets no scenario beside rc.9's run, because the PostgreSQL container image differs. Side by side, PostgreSQL's confirmation at 15,000/s offered held where rc.9's missed and stepped down to 12,500, and the sixteen-worker SQL Server cell rc.9 reran held in the run, at p99 1.3 s over two namespaces and 1.9 s over one against the 2.0 s target.
- **useacta.net.** The homepage states 14,857 fully executed, durably completed jobs per second on four PostgreSQL workers. The benchmark report is a page of the site.

### Known limitations

- On zone data that gives a zone negative daylight time, which is Europe/Dublin on Ubuntu 26.04, a cron in that zone stops at the spring clock change and skips the repeated hour in autumn: .NET 10 misreports the zone's skipped and repeated hours, and the cron calculation rests on its answers. Earlier candidates behave the same there. Declare such a schedule in `Europe/London`, which keeps the same clock. [Known limitations](./known-limitations.md#execution-model) name it.

## 1.0.0-rc.9

Tagged 2026-11-09. rc.9 makes deploys explicit with `jobs deploy`, moves the dashboard into its own package, gives operations and the HTTP contract one naming convention, and runs on SQL Server with READ_COMMITTED_SNAPSHOT off as well as on. The schema changes: reprovision, as every pre-1.0 release asks.

### What a consumer must change

**Drop and reprovision every database an rc.8 build provisioned**: the baseline is re-cut, and nothing translates it.

**Enqueue options are written with the builder.** `IJobs.EnqueueAsync(input, JobEnqueueOptions? options)` and its transactional twin are gone, so the input form takes options the way the generated call does: `jobs.EnqueueAsync(input, new JobEnqueueOptions { DeduplicationKey = key })` becomes `jobs.EnqueueAsync(input, o => o.DeduplicationKey(key))`. `JobEnqueueOptions` stays as the value the builder builds, and a run-and-wait still takes its `JobExecutionOptions`.

**A typed run-and-wait goes through the job's call.** `IJobs.RunAndWaitAsync<TInput, TResult>(TInput input, ...)`, which needed both type arguments spelled out, is gone: `jobs.RunAndWaitAsync<ShipOrder, ShipmentLabel>(new ShipOrder(7))` becomes `jobs.RunAndWaitAsync(ShippingJobs.ShipOrder(new ShipOrder(7)))`, which answers the same `JobOutcome<ShipmentLabel>`. `RunAndWaitAsync(input)` without a result type stays.

**A scheduled definition's long-lived job is a permanent job, by every name.** Its job kind is `JobKindCode.Permanent`, code `permanent`, where it was `PermanentSlot` and `permanent-slot`: in the HTTP API's job `kind`, the jobs list filter, `jobs_view.job_kind`, and the CLI. A schedule whose occurrence waits on it while it is held, cancelled, or failed reads `job-unavailable` (`ScheduleEvaluationStatusCode.JobUnavailable`), where it was `slot-unavailable` (`SlotUnavailable`). The outbox source read names it `jobRef` (`ListOutboxSourcesItem.JobRef`), where it was `slotJobRef`.

**The operator views name their columns as the tables do, and only a decoded column gets a new name.** A view column is the table column's name (`namespace_name`, `definition_name`, `lane_name`), and a decoded label is the code column without `_code`: `job_status`, `job_priority`, `alert_kind`, `alert_origin`, `alert_severity`, `calendar_role`, `calendar_status`, `checkpoint_kind`, `checkpoint_status`, `definition_status`, `schedule_origin`, `schedule_status`, `step_status`, `worker_status`, and `entity` for the tagged or recorded entity's kind. `definitions_view` decodes its effective policies as `job_priority_effective`, `deadline_behavior_effective`, `event_recording_effective`, and `alert_profile_effective`. From 1.0 a view column is renamed or removed only in a major release.

**The outbox table's script moved to each provider's migrations class**: `PostgresOutboxDdl.CreateScript()`, `SqlServerOutboxDdl.CreateScript()`, and `SqliteOutboxDdl.CreateScript()` are `PostgresMigrations.CreateOutboxScript()`, `SqlServerMigrations.CreateOutboxScript()`, and `SqliteMigrations.CreateOutboxScript()`, with the same arguments and the same script.

**A step retries through its job.** A step body that throws fails the attempt: the job's `MaxAttempts`, `Backoff`, and Strict deadline retry it, and the retry replays the steps that succeeded and runs this one again. A step keeps no retry budget of its own, so `StepOptionsBuilder.MaxAttempts`, `Backoff`, `WithPolicy`, `BackoffInitialDelay`, `BackoffMaxDelay`, `BackoffMultiplier`, `BackoffJitter`, and `RetryWindow` are gone, with the matching `StepOptions` members: set the policy on the `[Job]` instead (`[Job("charge", MaxAttempts = 5, Backoff = "2s..1m")]`), and `AtMostOnce()` is the one step option.

- A wait, sleep, or child wait inside an ordinary step body works: the resume runs the body again up to the wait, which returns what it already has, and spends nothing. Inside an `AtMostOnce()` body it, and a reschedule or pause, throws `InvalidOperationException` at the call, before it writes anything, and a `RescheduleJobException` or `HandlerPauseException` the body throws itself exhausts the step the same way.
- `StepExhaustedException` is the failure of an `AtMostOnce()` body, which never runs again, and its `AttemptCount` and that constructor parameter are gone.
- `ctx.IsLastAttempt` is true when a retryable failure of this attempt would end the job for good, or a permanent job's current firing: the failures already charged leave no `MaxAttempts` budget for a retry, or the retry's backoff would land past a Strict deadline. It reads the budget, never the execution number, so a resume after a sleep or a wait leaves it false. A non-retryable exception ends the job on any attempt, so compensate with `catch (Exception ex) when (ctx.IsLastAttempt || ex is StepExhaustedException) { await ctx.RunStepAsync("release-stock", ...); throw; }`, best effort, since a crash on the last attempt skips the catch; see [Compensating on the last attempt](developer-guide.md#compensating-on-the-last-attempt).
- The step's attempt number and retry instant are gone from every surface: the `steps.attempt_number` and `steps.next_retry_at_utc` columns with the checks `ck_steps_attempt_number` and `ck_steps_terminal_no_retry`, the `attempt_number` and `next_retry_at_utc` columns of `steps_view`, `ListJobStepsItem.AttemptNumber` and `NextRetryAtUtc`, and `attemptNumber` and `nextRetryAtUtc` on `GET /jobs/{jobRef}/steps`. Removing a view column is a pre-1.0 change; from 1.0 only a major release removes one.
- `IActaTestHost.ForceStepRetryDueAsync` is gone, and no event carries the reason `step-retry-scheduled`.

**The test host's job helpers take a `JobLookup`, as `IJobs` does.** `IActaTestHost.RunOnceAsync`, `ForceJobDueAsync`, `ForceTimerDueAsync`, `ForceWaitTimeoutDueAsync`, `ForceGroupWaitTimeoutDueAsync`, and `ExpireExecutionLeaseAsync` take the job as a `JobLookup` where they took a `long` job id, and `RunOnceAsync(EnqueueJobResponse)` is that same one method. The enqueue's `JobHandle` or `EnqueueJobResponse` and a `JobRef` pass as they are, so a test drives a scheduled job by the ref `ISchedules.GetAsync` answers rather than resolving its id first; a call that passed an id passes `JobLookup.ById(id)`. A ref or deduplication key that matches no job throws `InvalidOperationException`.

**Operations follow one naming convention, and their public types follow them.** An operation is a verb and its subject, a facade method is that name without the facade's noun, and a part of an aggregate names the aggregate. The renames:

- `SetDefinitionOverridesResponse` is `UpdateDefinitionOverridesResponse`, as `IDefinitions.UpdateOverridesAsync` already said.
- `GetJobExplanationResponse` is `ExplainJobResponse`, as `IJobs.ExplainAsync` already said, and its parts `GetJobExplanationWait`, `GetJobExplanationLease`, `GetJobExplanationStep`, and `GetJobExplanationAction` are `ExplainJobWait`, `ExplainJobLease`, `ExplainJobStep`, and `ExplainJobAction`.
- `GetResultResponse` is `GetJobResultResponse`; `IJobs.GetResultAsync` keeps its name.
- `IJobs.GetCheckpointsAsync(job)` is `IJobs.ListCheckpointsAsync(new ListJobCheckpointsQuery(job))`, and `GetCheckpointsResponse` and `GetCheckpointsItem` are `ListJobCheckpointsResponse` and `ListJobCheckpointsItem`: it answers one page of the job's checkpoints by kind, then name, with `PageSize`, `Cursor`, and `IncludeTotal` as every list takes them, and an empty page rather than `null` for a missing job. `GET /jobs/{jobRef}/checkpoints` pages them over HTTP and answers 404 for an unknown job, and `GET /jobs/{jobRef}/detail` carries `checkpoints` as the first page (`items`, `nextCursor`, `hasMore`, `pageSize`, `totalCount`) instead of every checkpoint; in the OpenAPI document its items are `ListJobCheckpointsItem`, not `GetJobDetailCheckpoint`.
- `ITags.GetAsync(target)` is `ITags.ListAsync(new ListTagsQuery(target))`, and `GetTagsResponse` and `GetTagsItem` are `ListTagsResponse` and `ListTagsItem`: it answers one page of the target's tags by name in ordinal order, with `PageSize`, `Cursor`, and `IncludeTotal` as every list takes them, and an empty page rather than `null` for a target that does not exist. `GET /jobs/{jobRef}/tags`, `GET /namespaces/{jobNamespace}/tags`, `GET /tenants/{tenantName}/tags`, and `GET /definitions/{jobNamespace}/{jobName}/tags` answer that page (`items`, `nextCursor`, `hasMore`, `pageSize`, `totalCount`) and take `pageSize`, `cursor`, and `includeTotal`. Their outcomes are unchanged: 400 for a target that cannot be addressed, 404 for an unknown target, and 200 with an empty page for a target without tags.
- `GetCalendarResponse` no longer carries every version: `Versions` is replaced by `LatestVersion`, and `ShownStatus` is the status of `ShownVersion`. `ICalendars.ListVersionsAsync(new ListCalendarVersionsQuery(calendar))` answers one page of the family's versions, newest first, with `PageSize`, `Cursor`, and `IncludeTotal` as every list takes them, and an empty page for an unknown family; `GetCalendarVersion` is `ListCalendarVersionsItem`. `GET /calendars/{jobNamespace}/{calendarName}` answers `latestVersion` and `shownStatus` instead of `versions`, `GET /calendars/{jobNamespace}/{calendarName}/versions` pages the versions and answers 404 for an unknown family, and `GET /calendars/{jobNamespace}/{calendarName}/detail` answers the family with the first page of its versions (`calendar`, `versions`), which the dashboard's calendar page reads.
- `GetCalendarResponse` no longer carries the schedules that name the family: `Dependents` is gone, and `GetCalendarDependent` is `ListCalendarDependentsItem`. `ICalendars.ListDependentsAsync(new ListCalendarDependentsQuery(calendar))` answers one page of them, orphans included, by namespace, job, schedule, then binding, with `PageSize`, `Cursor`, and `IncludeTotal` as every list takes them, and an empty page for an unknown family. `GET /calendars/{jobNamespace}/{calendarName}` no longer answers `dependents`, `GET /calendars/{jobNamespace}/{calendarName}/dependents` pages them and answers 404 for an unknown family, and `GET /calendars/{jobNamespace}/{calendarName}/detail` carries their first page as `dependents`.
- `ExplainJobResponse.Steps` carries the job's newest 50 steps, and `StepsHasMore` says when older ones exist; `IJobs.ListStepsAsync` pages them all. The jobs CLI's `explain` says when it leaves older steps out, and its `--json` output carries `stepsHasMore`.
- `GetJobLineageMapResponse` carries the job's nearest 50 ancestors and newest 50 steps, with `AncestorsHasMore` and `StepsHasMore` beside `ChildrenHasMore`, and the dashboard's lineage map says when it leaves some out; `IJobs.ListStepsAsync` pages every step.
- `PreviewCalendarResponse.Schedules` lists at most 100 bound schedules, overdue ones first, and `SchedulesTotal` and `OverdueTotal` count them all; `ICalendars.ListDependentsAsync` pages every one. The dashboard's publish confirmation counts from the totals.
- `IJobs.GetJobIdAsync` is `IJobs.GetIdAsync`.
- `IJobs.UpdateJobInputAsync` is `IJobs.UpdateInputAsync`.
- `IJobs.EnqueueBatchAsync` is `IJobs.EnqueueJobsAsync`, both overloads, as its `EnqueueJobsResponse` already said.
- `RaiseSignalResponse` is `RaiseJobSignalResponse`; `IJobs.RaiseSignalAsync` keeps its name.
- `UpsertTagsResponse` is `UpsertTagResponse`, since `ITags.UpsertAsync` writes one tag.
- `RemoveTagsResponse` is `RemoveTagResponse`, since `ITags.RemoveAsync` removes one tag.
- `EvaluationStatusCode` is `ScheduleEvaluationStatusCode`, with `ScheduleEvaluationStatusCodeExtensions` and `ScheduleEvaluationStatusCodeJsonConverter`, as its code kind `schedule-evaluation-status` already said; in the OpenAPI document the schema `EvaluationStatusCode` is `ScheduleEvaluationStatusCode`. The member `evaluationStatus`, the `evaluation_status_code` column, and every value except `job-unavailable` (above) keep their names.
- In the OpenAPI document the schema `GetJobInputBodyResponse` is `StoredJobPayload`, with the same members: it is the shape of every payload a response carries, a job's input, its result, and a checkpoint's value alike. A payload a request carries is `JobPayloadBody`.
- In the OpenAPI document the request schema `SetDefinitionOverridesRequest` is `UpdateDefinitionOverridesRequest` and `TriggerScheduleNowRequest` is `TriggerScheduleRequest`, and `UpsertJobTagsRequest`, `UpsertNamespaceTagsRequest`, `UpsertTenantTagsRequest`, and `UpsertDefinitionTagsRequest` are one schema, `UpsertTagRequest`, the body of the tag upsert by name below.
- `ISchedules.TriggerNowAsync` is `ISchedules.TriggerAsync`, and `TriggerScheduleNowResponse` is `TriggerScheduleResponse`; the `/trigger` route and the `schedule.triggered` event keep their names.
- `ListOutboxQuarantinedQuery`, `ListOutboxQuarantinedResponse`, and `ListOutboxQuarantinedItem` are `ListQuarantinedOutboxQuery`, `ListQuarantinedOutboxResponse`, and `ListQuarantinedOutboxItem`, as `IOutbox.ListQuarantinedAsync` already said.
- `IJobs.GetInputTemplate` is `IDefinitions.GetInputTemplate` and `GetInputTemplateResponse` is `GetDefinitionInputTemplateResponse`, since it reads a definition's input contract; its route `GET /jobs/input-template?jobNamespace=&jobName=` is `GET /definitions/{jobNamespace}/{jobName}/input-template`.
- `GET /capabilities` answers the Acta package version as `engineVersion`, not `version`, as a worker already reports it.
- The calendars list filter `nameSearch` is `nameContains`, and `ListCalendarsQuery.NameSearch` is `NameContains`, as the namespaces, tenants, and definitions lists already call theirs.
- The jobs list filter `recurringOnly` is replaced by `kind`, an exact job-kind code (`kind=permanent` or `kind=ordinary`), and `ListJobsQuery.RecurringOnly` by `Kind`. It lists every job of that kind, so a permanent job whose schedules were all dropped is listed too, where `recurringOnly` listed only jobs a live schedule was bound to. The dashboard's Recurring jobs view is Permanent jobs, at `#/jobs?view=permanent`.
- A control response's `action` is kebab-case, as every other wire code is: `not-found`, `version-conflict`, and `already-in-state` replace `notFound`, `versionConflict`, and `alreadyInState`; `applied`, `rejected`, `accepted`, and the enqueue actions `inserted` and `deduplicated` are unchanged.
- The `reasonCode` on an enqueue's 409 problem is kebab-case, such as `route-unknown` for `EnqueueRejectionReason.RouteUnknown`, not the C# member name.
- The jobs CLI's `--json` output writes a job status, a checkpoint kind, and a step status as their codes (`paused`, `signal`), and an action and the `debug` run verdict kebab-case (`not-found`, `rearmed`), as the HTTP API does; the plain-text output is unchanged.
- The jobs CLI's `--json` output names a job's namespace and name `jobNamespace` and `jobName` (`info`, `explain`) and a creation instant `createdAtUtc` (`info`, `events`), not `namespace`, `name`, and `createdUtc`, as every other surface does; the plain-text output is unchanged.
- The OpenAPI document says what the server reads and writes, so regenerate a client generated from it: paths sit below the server `/acta/api` (`/v1/jobs/{jobRef}`) and a client takes the mount's API root as its base URL, while the URLs the server answers are unchanged; every code is an open string whose `x-acta-known-values` lists the values this version writes, and whose description lists them too, with what each means where the code family says, and says other values may appear, beside one example; an integer is a number only; a response requires every member the server always writes, and a member it leaves out when null is optional and never null; a request requires only the members the server refuses without and refuses unknown members; every operation, reads included, lists the 401 a host's authentication answers and the 403 the local-only guard or the permission check answers; an operation lists another status only where it can answer it: 413 and 415 where it reads a body, 400 where a route key, query value, header, or body can be malformed, and 503 where it reads the database; raw JSON, the signal value and a job's input, is an inline schema that says any JSON value, so the document has no `JsonElement` component; a list's `pageSize` and a preview's `limit` declare their minimum of 1 and their default and say the cap above which the server clamps; the capabilities' `provider` is an open code, `DbProvider`, whose known values are `mssql`, `pg`, and `sqlite`; and the refused enqueue's `reasonCode` and the schedule preview's 409 problem are documented.
- An operation id in the OpenAPI document is the operation's name in camelCase, not an id derived from its route, so a client generated from it names its methods differently: `GetJobsByJobRef` is `getJob`, `GetJobsByKey` is `getJobByDeduplicationKey`, `PostJobsByJobRefPause` is `pauseJob`, and `GetJobsByJobRefTags` is `listJobTags`.
- The job lookup by deduplication key `GET /jobs/by-key?jobNamespace=&deduplicationKey=` is `GET /jobs/by-deduplication-key?jobNamespace=&deduplicationKey=`, with the same parameters and answers, and `GET /jobs/by-key` is gone.
- A code filter takes exactly the kebab code the API writes, such as `status=ready` or `deliveryStatus=retry-after`; the C# member name in any casing (`Ready`, `READY`, `RetryAfter`) and the code's number answer 400 naming the parameter. This covers `status` on `GET /jobs`, `/workers`, `/tenants`, `/namespaces`, and `/definitions`, `origin` on `GET /schedules`, `role` on `GET /calendars`, and `severityAtLeast` and `deliveryStatus` on `GET /alerts`; `eventCode` and `entityKind` already took only the code. A dashboard bookmark that carried a member name, such as `#/workers?status=Dead`, needs the code.
- `JobPurgeBlockedException` is gone. A purge of a job whose events the alert projection has not processed yet is rejected as the purge's other refusals are: `IJobs.PurgeAsync` answers `ControlAction.Rejected` with the job's status and deletes nothing, and `POST /jobs/{jobRef}/purge` answers 409 with that response, `action` `rejected` and the job's `status`, instead of a problem titled `Purge blocked.`. Purge it again after the next `sys.alerts` pass.
- The definition controls require their expected version: `expectedVersion` on `PUT /definitions/{jobNamespace}/{jobName}/overrides` and `POST /definitions/{jobNamespace}/{jobName}/retire`. A request without it answers 400 naming it, where an omitted one used to mean 0 and so matched a definition nobody had edited. Send 0 for a definition's first version.
- A calendar verb's expected version is optional, and leaving it out skips the check, so a deploy step names no version it cannot know. `ICalendars.SaveDraftAsync` takes `int? expectedLatestVersion = null`, `ICalendars.ArchiveAsync` takes `int? expectedCurrentVersion = null`, and `ICalendars.PublishAsync(calendar, candidateVersion, expectedCurrentVersion = null, ...)` takes the candidate first, where it took `(calendar, expectedCurrentVersion, candidateVersion, ...)`: both are `int`s, so a call that passed both by position compiles and swaps them; name them, or drop the expected version. Over HTTP `expectedLatestVersion` and `expectedCurrentVersion` may be left out of the draft, publish, and archive bodies; a value sent is checked as before.
- `ICalendars.SaveDraftAsync` throws `CalendarDefinitionException` for a definition that does not compile, its message and `Problems` listing every problem with its JSON path, where it answered `ControlAction.Rejected` with them in `Problems`; a role or name clash and a stale version are still answers. `POST /calendars/{jobNamespace}/{calendarName}/drafts` answers such a definition as before, 409 `rejected` with the `problems`.
- A full replace is a `PUT`: `PATCH /tenants/{tenantName}` and `PATCH /namespaces/{jobNamespace}` are `PUT` with the same bodies, and `PATCH /definitions/{jobNamespace}/{jobName}` is `PUT /definitions/{jobNamespace}/{jobName}/overrides`, whose `overrides` is required. The tenant and namespace updates still clear a member their body leaves out. The PATCH routes are gone. The operations keep their OpenAPI ids, `updateTenant`, `updateNamespace`, and `updateDefinitionOverrides`.
- `GET /definitions/{jobNamespace}/{jobName}` answers the operator's overrides as one member, `overrides`, in the shape `PUT /definitions/{jobNamespace}/{jobName}/overrides` takes, in place of the fifteen flat members `priorityOverride`, `maxAttemptsOverride`, `concurrencyLimitOverride`, `rateLimitOverride`, `backoffOverride`, `executionTimeoutSecondsOverride`, `deadlineSecondsOverride`, `deadlineBehaviorOverride`, `jobRetentionSecondsOverride`, `eventRecordingOverride`, `alertProfileOverride`, `alertChannelNameOverride`, `runbookUrlOverride`, `displayNameOverride`, and `descriptionOverride`; the declared and effective members are unchanged, and `GET /definitions` keeps its flat override members. In the SDK, `GetDefinitionResponse.Overrides` is a `DefinitionPolicyOverrides` in place of `PriorityOverride` and the fourteen others. In the OpenAPI document `DefinitionPolicyOverrides` is the schema of both.
- `PUT /definitions/{jobNamespace}/{jobName}/overrides` requires every member of `overrides`, null to clear that override: a body that leaves one out answers 400 naming it, where it used to clear that override. Send the `overrides` a read answered, with the members you change. `IDefinitions.UpdateOverridesAsync` is unchanged: a member its `DefinitionPolicyOverrides` leaves out is null.
- A payload inside a JSON body is `JobPayloadBody` in a request and `StoredJobPayload` in a response: a JSON payload is `{ "json": <the value itself> }`, any JSON value with `null` included, embedded rather than a string of JSON text, and any other format is `{ "base64": "AQID", "formatId": 128 }`; a `json` of `null` beside `base64` counts as left out, so a client that writes every member is accepted. A response adds `formatId` and `formatName`, `byteLength` and `truncated` in place of an oversized body, and `malformed` beside `base64` for stored JSON that is not one JSON value; a request that sends one of those four answers 400 naming it. `POST /jobs` takes its input as that envelope in `input`, and its top-level `base64` and `formatId` are gone. Replacing a job's input is `PUT /jobs/{jobRef}/input` with `{ "input": <envelope>, "reasonMessage": ... }`, `input` required, and a `base64` input keeps the job's binary format, so its `formatId` is the stored one; `POST /jobs/{jobRef}/input` is gone. The job detail's `input` is absent for a job with no input, as `result` already was for a job with no result.
- `GET /calendars/{jobNamespace}/{calendarName}` and its `/detail` answer the shown version's `definition` as the JSON object itself, the stored definition byte for byte, where they answered a string of JSON text, so a client edits the read's `definition` and sends it back as a draft's without parsing it first. The SDK is unchanged: `GetCalendarResponse.Definition` is that JSON as text, which `ICalendars.SaveDraftAsync` takes.
- A calendar definition is stricter in two places, and a draft that breaks either is refused with the member's path. The kinds that only combine other definitions, `union`, `intersection`, `subtraction`, and `at-opening`, refuse a `timeZone`, which they took and ignored; set it on the operands. An excluded range's `fromUtc` and `toUtc` are UTC with a `Z`, such as `2027-01-15T16:00:00Z`: a value with an offset is refused, and so is one with neither, which was read in the server's own zone.
- A tag is upserted by its name: `POST /jobs/{jobRef}/tags`, `/namespaces/{jobNamespace}/tags`, `/tenants/{tenantName}/tags`, and `/definitions/{jobNamespace}/{jobName}/tags` with `{ "name", "value" }` are `PUT .../tags/{tagName}` with `{ "value": ... }`, as `DELETE .../tags/{tagName}` already was. The name in the path is normalized as the body's name was, and a `name` member in the body answers 400. The POST routes are gone. The operation ids stay `upsertJobTag`, `upsertNamespaceTag`, `upsertTenantTag`, and `upsertDefinitionTag`.
- `IJobs.PurgeAsync(job, actor, ct)` is `IJobs.PurgeAsync(job, reasonMessage, actor, ct)`, as the other job controls take their reason; a call that passed the actor by position now passes it as the reason, so name it: `actor: name`.
- A definition calls what its handler returns a result, as a job does: `outputTypeName`, `outputFormatId`, and `outputFormatName` are `resultTypeName`, `resultFormatId`, and `resultFormatName` on `GET /definitions/{jobNamespace}/{jobName}`, and `outputTypeName` is `resultTypeName` on `GET /definitions`; `GetDefinitionResponse.OutputTypeName`, `OutputFormatId`, and `OutputFormatName` are `ResultTypeName`, `ResultFormatId`, and `ResultFormatName`, and `ListDefinitionsItem.OutputTypeName` is `ResultTypeName`; and `definitions_view`'s `output_type_name` and `output_format_name` are `result_type_name` and `result_format_name`, as the `definitions` columns are. The handler side follows: `[Job(OutputFormat = ...)]` is `[Job(ResultFormat = ...)]`, and `JobDescriptor.OutputType`, `OutputPayloadFormat`, and `SerializeOutput` are `ResultType`, `ResultPayloadFormat`, and `SerializeResult`.
- `ActaEndpointOptions.RequireControlConfirmationHeader` is `RequireControlConfirmation`, since the header is one of three ways a control is confirmed; `ControlConfirmationHeaderName` keeps its name.
- Mapping throws `ArgumentException` when `ControlConfirmationHeaderName` is empty or one of the five CORS-safelisted request headers, `Accept`, `Accept-Language`, `Content-Language`, `Content-Type`, and `Range`, in any casing, since a page on any origin may send those without a preflight.
- A control passes with the header `X-Acta-Control: true`, a JSON content type, or a `Bearer` authorization header, none of which a page on another origin can send without a CORS preflight. A call with none of the three answers 400 titled `Control request not confirmed.` before its route key or body is read. The OpenAPI document no longer lists the header as a parameter of each control and states the rule once in its introduction: a client generated from it sends the header itself on a call with no body and no bearer token.
- `IActaControlAuthorizer` is removed, with `ActaControlVerdict` and `ActaControlContext`; authorize controls with `RequirePermissions`, or with the host's authorization on the mapped group.
- `ActaDashboardOptions.Enabled` is removed. To map the API without the dashboard, call `MapActaApi(pattern + "/api")` in place of `MapActa(pattern, o => o.Enabled = false)`; it serves the same URLs.
- `IActaBuilder.DisableCli()` is removed: every host runs `<app> jobs <verb>`, and `jobs` is reserved as the first argument after host switches. An app that took `jobs` as its own first argument names it differently.
- `ApplyMigrationsOnStartup` is `MigrateOnStartup` on every provider's options: `j.UseSqlite(o => o.MigrateOnStartup = true)`.
- `JobsOptions.RegisterSystemJobs` is `JobsOptions.RunSystemJobs`.
- **A worker start no longer writes definitions or schedules; a deploy does.** Run `<app> jobs migrate` (schema, then jobs) or `<app> jobs deploy` (jobs alone) once per release, before the new workers start. In development, `MigrateOnStartup = true` makes startup do both, so `dotnet run` stays one step; it writes nothing in a namespace a deploy verb has deployed. A worker refuses to start, naming `jobs deploy`, when nothing has been deployed in its namespace, when the namespace has deployed versions and its own is not one of them, or when it declares a job that has no definition there. `jobs debug` runs a stored job from any build and writes no definition. `ActaTestHost` deploys its jobs at start as a development start does, whatever the flag says, so it too leaves a namespace a deploy verb has deployed alone. See [Deploying jobs](operator-guide.md#deploying-jobs).
- `JobsOptions.ManifestGenerationUtc` is removed, and a build's file time no longer orders registrations: builds do not compete, because only a deploy writes and the namespace remembers which versions have deployed. The startup warning about it is gone. `GetDefinitionResponse.ManifestGenerationAtUtc`, `manifestGenerationAtUtc` on `GET /definitions/{jobNamespace}/{jobName}`, and the `manifest_generation_at_utc` column of `definitions` and `definitions_view` go with it.
- `namespaces.catalog_hash` is removed. It let a worker start skip its schedule registration; a worker start registers nothing now, and a job's schedules are part of `definitions.definition_hash`.
- The dashboard is the package `Acta.Dashboard`: `MapActa` and `ActaDashboardOptions` live there, in the namespace `Acta.Dashboard`. A host that calls `MapActa` references `Acta.Dashboard`, which brings `Acta.AspNetCore`, and adds `using Acta.Dashboard;`. `Acta.AspNetCore` is the HTTP API alone, and `MapActaApi` is unchanged. URLs and the wire are unchanged.
- An outbox discard names its rows or says all of them: `POST /outbox/{jobNamespace}/discard` takes `outboxIds`, at least one, or `"all": true`, exactly one, and neither or both answers 400 naming the two, where a body without `outboxIds`, or no body, deleted every quarantined row of the namespace. A discard that sent no ids sends `"all": true`. The body is required, so a call with none answers 415, or 400 for an empty JSON body. `IOutbox.DiscardAsync` takes `bool all = false` after `outboxIds` and throws `ArgumentException` unless exactly one of them selects rows, so a call that passed no ids passes `all: true`, and a call that passed the reason by position names it. The requeue is unchanged: without `outboxIds` it takes every quarantined row.
- `UpdateJobInputResponse`, `PurgeJobResponse`, and `RaiseJobSignalResponse` no longer carry `Version`, and `PUT /jobs/{jobRef}/input`, `POST /jobs/{jobRef}/purge`, and `POST /jobs/{jobRef}/signals/{signalName}` no longer answer `version`, which these controls always left null. Read through `IControlResponse`, their `Version` is still null.
- Calendars declared in code are removed: `[Calendar]`, `IActaBuilder.AddCalendar`, and `IActaBuilder.AddAvailabilityCalendar` are gone, `IActaCalendar` and `IActaAvailabilityCalendar` are no longer extension points, and `CalendarContext`, `AvailabilityContext`, `CalendarDescriptor`, `JobDescriptorManifest.Calendars`, and the diagnostic `ACTA0128` go with them. A schedule's `Calendar` and `Availability` name a published catalog family, in the namespace or shared in `sys`. Move a code calendar's rule to a definition of one of the kinds, a cron, or an interval, and publish it before the deploy of the jobs that name it: a deploy whose schedule names a calendar with no published version fails.
- A deploy whose schedule names a calendar that is not ready fails before it writes anything, and its error lists every such schedule as `namespace/job/schedule` with the calendar and the reason: no published version, a version published under the other role, or a version this build cannot read. The 409 a schedule preview answers for such a calendar is titled `Calendar not available.` and carries the same reason.
- The jobs CLI reads a bare integer target as a deduplication key, never as the internal id, so `jobs cancel 4711 --ns billing` acts on the job whose deduplication key is `4711`, where it acted on internal job 4711 in any namespace. The internal id is `id:<n>`, as on the HTTP API, and only `info`, `status`, `result`, `events`, and `explain` take it; a control given one exits 64. Only those reads take a missing target from the clipboard, and they print the target they took to stderr; a control with no target exits 64.
- `EventRecordingCode.Off` is gone, and `Failures` is the leanest level: declare `EventRecording = EventRecordingCode.Failures` where a job declared `Off`, and override with `failures` where an override said `off`. A `Failures` job records its failed, orphaned, and finally failed attempts, the success that recovers from one, and a crash recovery's release of its stranded lane, and under an enabled alert profile a one-shot's success past its first attempt: what an `Off` job with an alert profile recorded, plus the lane release. Id 0 is `EventRecordingCode.Unspecified`, code `unspecified`, as in the other code families: the generator refuses it with `ACTA0105`, registration refuses it from a hand-built descriptor, and an override of `unspecified` overrides nothing.
- `ExplainJobLease.WorkerName` is `ExplainJobLease.WorkerVersion`, and the explanation's `lease.workerName` on `GET /jobs/{jobRef}/detail` and in `jobs explain --json` is `lease.workerVersion`: the deployment version of the worker holding the lease, alone. A client that showed it composes the label with `lease.workerRef`, as the CLI and the dashboard do; `lastExecutedBy` is still the composed label, `wrk_... (version 1.0.0)`.

### Additions

- **A schedule can be finite.** `[Schedule("hourly", Cron.Hourly, StartAtUtc = "2027-12-01T00:00:00Z", EndBeforeUtc = "2028-01-01T00:00:00Z")]` bounds a schedule to the occurrences in [start, end), each bound a UTC instant written with a `Z` and either one optional; stored as `schedules.start_at_utc` and `schedules.end_before_utc` (`ck_schedules_bounds` holds the start earlier than the end), shown in `schedules_view`, and answered as `startAtUtc` and `endBeforeUtc` by `GET /schedules` and `GET /schedules/{jobNamespace}/{jobName}/{scheduleName}`, which the dashboard's schedule page shows as its bounds. The bounds are on the occurrences' own instants: the first is the first at or after the start, an interval with a start steps on the start's grid, and an occurrence before the end that is evaluated after it is decided by the misfire and expiry policies as any late one. Past the end the schedule reads `exhausted`; a build that extends the end retimes it, and declaring a bound on a running schedule retimes it too, discarding its undecided occurrences as any retime does. A trigger fires whatever the bounds. The generator reports `ACTA0129` for a bound that is not a UTC instant or a start not earlier than the end, and a worker refuses a hand-built descriptor with the same fault at start. The init migration is re-cut as `M20261108075926`.
- **A calendar deploy step runs again as it is.** A draft whose definition the family's latest version already holds, compared by content rather than layout, writes no version and no event and answers `already-in-state` (`ControlAction.AlreadyInState`) with that version, whatever expected version it sent; a definition an archived latest version holds saves a new draft. Publishing the version already current answers `already-in-state` too, and retimes nothing, records nothing, and is not refused for an overdue occurrence; of two publications of one draft at once, the second answers so. Both answer 200 over HTTP, and the dashboard's calendar page reports either as done and shows the version current.
- `ListCalendarsQuery.LatestStatus`, `latestStatus` on `GET /calendars`, lists only the families whose latest version has that status, so `latestStatus=draft` lists every family with a version waiting to be published, and `includeTotal` counts the filtered families. The dashboard's calendar list filters by it and marks a family that live schedules bind but that has no current version. Its calendar page shows a saved version as text and opens the form only for a new draft, names beside the publish button at most how many bound schedules a publication retimes and what its forecast adds and removes, and disables Archive calendar while live schedules bind the family, saying how many.
- The OpenAPI document states two rules of the payload envelope it left to prose: `JobPayloadBody` has at least one member, and its `formatId` is 1 to 255. Which member goes with which stays in the descriptions, since a client that writes every member sends nulls beside the one it means.
- The OpenAPI document states what the server holds a request to beyond its types: the enqueue's `delaySeconds` is at least 0, and a `not` refuses `delaySeconds` and `nextRunAtUtc` both with values; the tenant and namespace texts carry their length caps, a tag value its cap and no control character, the enqueue's `tags` their count, the definition overrides their numeric ranges and the backoff's and runbook URL's caps, and a publication's `candidateVersion` its minimum of 1; and each name and key member carries the pattern of what its validator takes, the white space it trims and the capitals it folds included. Each path parameter carries its parser's pattern and an example, a job ref's taking `id:` and the job's number beside the ref on the routes that read the debug lookup where the host enables it. Each error an operation documents with a body carries one example, the problem document or control response the contract tests' host answered, and the document names its license by its SPDX identifier, `Apache-2.0`.
- **`<app> jobs migrate` applies Acta's migrations from a deploy step.** It runs the app with its own provider options, so it migrates the connection string and schema the workers use, prints each migration it applied or that the schema is up to date, then deploys the app's jobs as `jobs deploy` does, and exits 0 or 1. It never creates a PostgreSQL or SQL Server database and never touches an outbox table. See [Migration ownership](operator-guide.md#migration-ownership).

- **A definition names the release that introduced it, and a namespace the release it stands at.** `definitions.created_deployment_version` is set when a deploy first writes a definition and never changes; `definitions_view` shows it, and `GET /definitions/{jobNamespace}/{jobName}` answers it as `createdDeploymentVersion` (`GetDefinitionResponse.CreatedDeploymentVersion`). The namespace reads answer `deploymentVersion`, the namespace's current version (`GetNamespaceResponse.DeploymentVersion`, `ListNamespacesItem.DeploymentVersion`), null while no deploy verb has recorded one. The dashboard shows the introducing version on a definition's page and the deployed version on a namespace's, lists a namespace's deploys in its change history, offers `namespace.deployed` in the events filter, and marks a live worker whose version is not the namespace's current one.

- **`<app> jobs deploy` writes a release's jobs and records its version.** It writes the definitions and schedules of every namespace the host runs a worker for, in one transaction, and prints per namespace the definitions it added, changed, and left unchanged, with the active definitions the build no longer declares. A job is changed when its policy, its contract, or a schedule it declares for the environment differs from what is stored, since `definitions.definition_hash` now covers the declared schedules. Each run leaves a `namespace.deployed` event (code 23) naming the version, the one it replaced, and the jobs added and changed. The version is `JobsOptions.DeploymentVersion`: its first deploy in a namespace adds a row to the new `deployments` table (`deployments_view`), and it becomes the namespace's current version, `namespaces.deployment_version`. A version that deployed there earlier and is not the current one changes nothing and exits 0; `--force` deploys it and makes it current. It applies no migration. See [Deploying jobs](operator-guide.md#deploying-jobs).
- `PostgresMigrations.ApplyAsync`, `SqlServerMigrations.ApplyAsync`, and `SqliteMigrations.ApplyAsync` are the same apply from code, for a separate tool, and return the names they applied.
- `ApplyOutboxAsync` on each provider's migrations class creates the external outbox table in the producer's database when it is missing, once however many callers race, and leaves an existing table as it is.
- The CLI starts when `jobs` follows host switches such as `--environment Staging`. Before, a switch ahead of `jobs` booted the workers instead.
- A refusal at startup for a missing or foreign migration names all three ways to apply: `jobs migrate`, `ApplyAsync`, and the published script.
- `INamespaces.GetAsync(namespaceName)` reads one namespace by name, as `ITenants.GetAsync` reads a tenant: a `GetNamespaceResponse` with the members `ListNamespacesItem` carries, or `null` when there is no such namespace. `GET /namespaces/{jobNamespace}` serves it, answering 404 for an unknown namespace and 400 for a name that is not a namespace name, and the dashboard's namespace page reads it instead of searching the list.
- `IJobs.ListStepsAsync(new ListJobStepsQuery(job))` reads a job's steps, one page newest first: each step's name, status, the failure that ended an at-most-once step, and when it was started and last written, as `ListJobStepsItem`, with `PageSize`, `Cursor`, and `IncludeTotal` as every list takes them, and an empty page for a job that does not exist. `GET /jobs/{jobRef}/steps` serves the same page and answers 404 for an unknown job.
- `GET /jobs/{jobRef}/input` and the new `GET /jobs/{jobRef}/result` answer the payload itself as the body, never truncated: a JSON payload as `application/json` with the stored bytes, any other format, and a stored JSON payload that is not one strict JSON value, as `application/octet-stream` with the format id in the `X-Acta-Payload-Format` header, 204 when the job has no input or no result yet, and 404 for an unknown job. Before, the input read answered the payload inside a JSON envelope.
- The OpenAPI document carries one example for each JSON request body and each JSON 200: a request the server accepts and the body it answers, taken from the contract tests' host rather than written by hand, and checked against its schema.
- The OpenAPI document describes a calendar definition. `definition` on the draft save and on the calendar reads is the schema `CalendarDefinition`, one object whose `kind` names the definition's shape, with every kind's members and their formats; each member's description names the kinds that take it and says when they require it, and the server refuses a member the definition's kind does not take. A generated client builds a definition from typed members where it took an untyped object.
- `ActaEndpointOptions.RequirePermissions` makes Acta authorize every request against the host's policy named for the operation's permission, `acta.read`, `acta.enqueue`, `acta.control`, or `acta.admin` (the constants of `ActaPermissions`), and mapping throws when a policy is missing. A call with no credential is challenged by the host's scheme: an API route answers 401 with the scheme's `WWW-Authenticate` challenge and never a redirect; a dashboard page answers as the scheme does; and with no authentication scheme registered both answer a plain 401. The one exception on an API route is a scheme whose challenge writes its own body, as OpenID Connect in form-post mode does. A caller without the permission gets a 403 that names it, and an `AllowAnonymous` on the group does not lift the check. See [Permissions](operator-guide.md#permissions).
- `ISchedules.GetAsync(schedule)` reads one schedule by its path, in any status: a `GetScheduleResponse` with the members `ListSchedulesItem` carries, or `null` when the path names no schedule. `GET /schedules/{jobNamespace}/{jobName}/{scheduleName}` serves it, answering 404 when the path names none and 400 for a path segment that is not a name.
- `TriggerScheduleResponse.JobRef`, `jobRef` on `POST /schedules/{jobNamespace}/{jobName}/{scheduleName}/trigger`, is the ref of the job the call fired: the permanent job on a permanent schedule, a new job on a per-occurrence one, and `null` unless the call was applied. Applied means the job was made ready, not that it ran.
- The OpenAPI document and the operator guide say where a schedule's events are read, since a schedule has no events route: a permanent schedule's at `GET /jobs/{jobRef}/events` with the schedule's `jobRef`, and every schedule's, a per-occurrence one's included, at `GET /definitions/{jobNamespace}/{jobName}/events`, each event naming its schedule in its details.
- `GET /capabilities` answers `permissions`, the permissions this caller holds: under `RequirePermissions` the ones whose policy the caller satisfies, otherwise all four. The dashboard shows a control only to a caller who holds the permission its route needs, gates the definition page's overrides and retire and the tenant register link that it showed to everyone, and shows the read-only mark to a caller who holds no write permission.
- A `PerOccurrence` definition may declare a `Deadline`: each root's deadline counts from its admission, and a Strict one cancels an overdue root without running it and releases its charge. A permanent job's definition still may not, and the deploy refuses it.
- A purge records the operator's reason, as every other control does: `POST /jobs/{jobRef}/purge` takes `reasonMessage`, which answered 400 before, and the `job.purged` event carries it as its message. The dashboard's delete asks for a reason.
- `ListWorkersItem.Stale`, `stale` on each worker of `GET /workers` and of the job detail, says whether a live worker has sent no heartbeat within this deployment's lease window, `JobsOptions.LeaseTtlSeconds`, judged on the database clock: the window the HTTP overview counts `staleWorkerCount` by. The dashboard's workers list and the overview's workers table mark such a worker stale from it, where the list judged it in the browser against a fixed 180 seconds and the overview did not mark it.
- `resultTypeName` on `GET /jobs/{jobRef}/detail` is the type the job's definition declares it returns, as its code spells it, and null when it declares none. The job page reads it: a job whose definition returns nothing says it returns no result, where it said "No result yet" forever.

### Fixes

- Under `RequirePermissions`, a dashboard whose sign-in lapsed showed "HTTP 401" in every grid and control and kept polling. The first 401 now shows one banner with a Reload button, and the page sends nothing more until it reloads.
- A cancel, a retire, or crash recovery raises the parent's child latch in a call after its own commit. A child restarted and succeeded in between had its Succeeded latch overwritten by that late raise, so the parent took the cancelled or failed branch while the child stood Succeeded. The raise now writes nothing when the child holds another status, and names no execution, so a parent whose child succeeded again reads the newer result.
- On PostgreSQL, a signal raised while a bounded wait on it expired could overwrite the Expired checkpoint with Set, so a wait that had answered TimedOut replayed as signalled. The raise reads the checkpoint again once it holds the job.
- A schedule a deploy bound to a calendar while that calendar was being published kept the old version's cursor, with no next occurrence when the old version was exhausted. The publication now plans again when a schedule naming the family appears, and a deploy that binds a shared calendar waits for its publication.
- A slow calendar read, such as a preview's, could point a worker's planning at the previous version after a publication, and the admitter then saved an exhausted cursor for a schedule with future occurrences. Each plan now uses the versions its own read found.
- On SQL Server, the second deploy of an interval schedule with no start saw its anchor, stored to the millisecond, as a timing change and retimed it, dropping occurrences still owed under `CatchUpAll`. A new anchor is a whole millisecond.
- A deploy from a host with other time-zone data, such as another OS image or one updated since, retimed every zoned schedule (a cron, a calendar, or one with an availability calendar) and discarded its undecided occurrences, a `CatchUpAll` backlog or a paused schedule's pending window among them, because the timing fingerprint hashed the rules that host read for the zone. The fingerprint now names the zone by its declared id; what a rule change does is in [known limitations](known-limitations.md).
- `sys.retention` deleted at most 50,000 rows a section per hourly pass, so a namespace expiring more than about fourteen jobs a second fell behind for good. A pass that reaches that budget with rows still expiring runs again at once.
- A typed wait whose job an operator restarted between the wait's success read and its result read threw "succeeded but stored no result"; it now keeps waiting for the job's next outcome, within its budget.
- `jobs explain` said a retired definition's permanent job resumes when a build starts, where a deploy that declares it does, and predicted Failed for a permanent job past its budget, which recovery returns to Idle.
- An override or a retire that waited for its namespace behind a deploy committed an older timestamp than the deploy's, so workers, which reload policy when the namespace's newest definition timestamp moves, ignored it until the next edit. Every definition edit now stamps after the namespace lock and past its newest timestamp.
- On SQL Server, concurrent deploys of different namespaces could deadlock writing and reading definitions, since a scan there locked or waited on every namespace's rows. Each now seeks its own namespace's rows.
- `IJobs.GetStatusAsync` answered an undefined value, whose description throws, for a status a newer Acta wrote, where the full job read answers `Unspecified`. It answers `Unspecified` too.
- Two first drafts of one calendar name saved at the same moment, one shared and one in a namespace, could both land, and the namespace's calendar read then failed on the name. A draft save holds the name while it checks the other scope, so the second is rejected as it is at any other time.
- On SQL Server, two first calendar drafts in a namespace no worker or deploy had created yet, or a first draft racing the namespace's first deploy, could fail one call with a duplicate-key error on the namespace's name. A draft now holds the namespace name's lock, as a deploy does, before it creates the namespace.
- `ListCalendarsItem.DependentCount`, `dependentCount` on `GET /calendars`, counted the schedules of a retired definition. It counts the live bindings an archive counts: schedules not orphaned, of a definition not retired.
- A published calendar version that a worker's build cannot read, such as one with a kind a later Acta added, parks the schedule that names it as `evaluation-error` with the reason. It stopped every schedule of the namespace from being admitted on that worker.
- The docs, the code descriptions, and the dashboard call a scheduled definition's long-lived job a permanent job, never a slot. Steps, variables, signals and timers are named directly in place of "durable slot", a concurrency limit counts concurrency slots, and executor capacity counts executors. The developer guide's sections are now "Steps, variables, signals and timers" and "Renaming a step, variable, signal or timer", so links to the old headings need updating. On SQL Server the application lock on a checkpoint is named `<schema>.checkpoint:<job id>:<kind>:<name>`, and a refused step, checkpoint, or rate lock says `ACTA:STEP_LOCK`, `ACTA:CHECKPOINT_LOCK`, or `ACTA:RATE_LOCK` in place of `ACTA:SLOT_LOCK`; the error number stays 51205.
- On SQL Server, an install refuses a system database and never changes the settings of a database that already exists. Only `MigrateOnStartup`, when it creates the database, turns `READ_COMMITTED_SNAPSHOT` on in it, as EF Core does. Before, the startup migration and the published script turned it on in any database, which disconnected every session in it once. Acta runs with it on or off.
- On PostgreSQL, a batch enqueue, the outbox relay's included, failed with `permission denied for sequence jobs_job_id_seq` under a login with table privileges only. The schema now grants USAGE on that sequence to PUBLIC.
- On SQL Server with `READ_COMMITTED_SNAPSHOT` off, a read that scanned the newest jobs took page locks that enqueues, claims and completions queued behind, which showed as 30-second timeouts and deadlocks under load. `jobs` and `jobs_state` now take row locks only; `ALTER INDEX ... REORGANIZE` refuses their indexes, and `REBUILD` works.
- `LocalOnly = false` keeps the loopback guard on every endpoint that carries no authorization. The guard is lifted under `RequirePermissions` or `UnsafeAllowAnonymousRemoteAccess`, and otherwise only from an endpoint that requires the host's authorization (`RequireAuthorization`), its own or a parent group's, with no `AllowAnonymous` over it; any other endpoint answers a remote request 403. A fallback policy does not lift it, because the framework refuses to serve an endpoint that requires authorization when the authorization middleware is missing and makes no such check for a fallback policy. Before, any `ConfigureEndpoints` hook lifted the guard from every endpoint, so an empty one exposed the API to remote callers with no authorization. A host that authorizes outside ASP.NET Core, at a proxy or on the network, sets `UnsafeAllowAnonymousRemoteAccess = true`.
- `LocalOnly` admitted every request with no remote address, which Kestrel reports on a Unix socket, so a host behind a reverse proxy on a socket served the local-only endpoints, and its controls when enabled, to any caller. Such a request now passes only when it names the host `localhost` or an IP, as a loopback one must.
- A `limit` below 1 on `GET /schedules/{jobNamespace}/{jobName}/{scheduleName}/preview` and `GET /calendars/{jobNamespace}/{calendarName}/preview` answers 400 naming the parameter, as the OpenAPI document's minimum of 1 says. Before, it was read as 1.
- A control with an optional body acts with its defaults when the request declares application/json and sends no bytes, as a generated client does; it answered 400.
- `ControlAction` and `EnqueueJobAction` carry their JSON converters on the type, as every code does, so a host that serializes a control or enqueue response itself, from its own endpoint or with `JsonSerializer`, writes `rejected` and `not-found` as the API does. A host that had mapped the API wrote the member names, `Rejected` and `NotFound`, beside `succeeded`.
- A per-occurrence schedule's `outstanding_count` could fall below its unsettled roots, so it admitted past `MaxOutstanding`, and once the count reached 0 the next release failed its completion batch on `ck_schedules_state_outstanding_count` at every retry. On SQL Server a retire released a root that was claimed or cancelled while the retire ran, and the root released it again when it settled; on PostgreSQL a completion batch carrying a stale execution of a root beside its current one released the root twice and could record the stale outcome. Each settlement now releases only the firings it settled itself, and a restart charges only the firing it reopens.
- On PostgreSQL and SQL Server, a concurrency key with a `ConcurrencyLimit` above 1 turned jobs away while slots were free: admissions that read the key at the same moment all picked the same free slot, and all but one re-armed after the bounce delay, so a batch of same-key jobs claimed together ran close to one at a time. An admission that loses a slot to another one now tries the next, and a job re-arms only when every slot is held.
- Recovery raised a cancelled parent's pending child latch again on every pass, until retention purged the parent and forever for a cancelled permanent job, and released a parent waiting on a job that was not its child with that job's outcome. A pass now raises only the latches a live parent holds on its own children.
- A deploy planned its schedules from a clock read before it took the schedule locks, so an admission that ran in between could admit an occurrence a retimed cursor then landed on again. Each deploy attempt reads the clock once it holds the locks.
- A per-occurrence schedule whose cursor landed on an occurrence it had already admitted failed every admission pass in its namespace on the root's deduplication key, so no other schedule there was admitted either. Such an occurrence is now passed over: no second root, no charge, and the cursor moves on.
- On SQL Server, an alert raise range-locked the deduplication key after its own, so raises of neighbouring keys waited for each other's commit, and with `READ_COMMITTED_SNAPSHOT` off its reads of the key's earlier incidents could reach other alerts and deadlock with another raise or a job purge. A raise now takes its own key's application lock and reads only that key's rows.
- On SQL Server with `READ_COMMITTED_SNAPSHOT` off, deploys of different namespaces deadlocked in storms: a deploy read its schedules' states by scanning every namespace's schedules, so two hosts that each deployed several namespaces waited on the schedules the other had just written, and every deploy whose scan reached those rows was chosen victim in turn. The read now seeks its own namespace's rows. The overview's schedule counts read without locks, as its job counts do, so they no longer deadlock with a deploy.
- On SQL Server, an enqueue in a caller transaction at repeatable read or serializable could look up its namespace by scanning every namespace's row and keep them all share-locked until the caller committed, which deadlocked with concurrent deploys of other namespaces. The lookup now seeks its own namespace and definition.
- On SQL Server with `READ_COMMITTED_SNAPSHOT` off, an admission pass, a calendar's preview, publication, archive, and draft, and the namespaces and calendar dependents lists could scan every namespace's schedules, calendars, or namespaces once a database held many, and wait on or deadlock with deploys of other namespaces. Each now seeks its own namespace's rows, and the two lists and a shared calendar's plan skip a row another transaction holds, as the job lists do.
- Every route reads a name as the rest of the API does, trimmed, folded to lowercase, and held to its kind's cap, and so do the facades behind it. The definition routes and `IDefinitions` read a padded or mixed-case key and refuse a key that is no name with 400 (`InvalidQueryException`), where they refused a padded name and answered 404 for one like `a..b`; `GET /definitions/{jobNamespace}/{jobName}/input-template` and `IDefinitions.GetInputTemplate` looked the key up exactly and refuse a non-name too. The schedule routes and `ISchedules` take a job name of up to 128 characters, as a job name does, where they refused one over 64. The namespace suspend, resume, and update and the namespace list's `nameContains` refuse a name over 64 characters, as every other namespace route does, where they took 128. A job's tag upsert and remove take its ref alone, as every job control does, so `id:<n>` is the 400 there on a host with `EnableNumericIdLookup`; that option's documentation said an `id:` it does not take answers 404, where it answers 400.
- The dashboard's job page, opened by `id:<n>`, sent its controls, signals, input edit, and tag writes to `id:<n>`, which those routes refuse; it now sends every call after the detail read to the job's ref.
- `JobLookup.ByRef`, and so every `IJobs` call given a `JobRef`, takes the all-zero job ref, `job_` and 32 zeros, as the well-formed ref no job is minted with, and finds nothing, as an alert's or a worker's all-zero ref already did. It threw `ArgumentException`, so a job read and a `jobRef` filter answered 500, a control answered 400, the CLI failed with exit code 1, and an app's own route that binds a `JobRef`, as the first-job sample's do, answered 500. Each now answers the miss: 404 on Acta's routes, null from a read, and exit code 2 from the CLI.
- The namespaces, definitions, and calendars lists' `nameContains` trims its fragment, where a padded one was the 400, and a blank one filters nothing. The namespaces list's takes a dot as the others do, so `billing.eu` finds the dotted namespace it names.
- The dashboard's Schedules page said a schedule is synced at host startup, where a deploy writes it: `jobs deploy`, `jobs migrate`, or a `MigrateOnStartup` start in a namespace neither has deployed.
- In a 1440 px window the dashboard's jobs table ran past its panel and hid the Next run and Attempts columns. A ref in the list now shows its tag and last 8 digits, with the whole ref in its tooltip and copy button, and the job name takes the spare width and ends in an ellipsis when the panel is narrow.
- On a host with one namespace, the dashboard's jobs list asked for a namespace scope before it filtered by job name or jumped to a deduplication key. Both now look in that namespace; with several, they still ask. A link with a job name and no scope listed every job while the Job name box still showed the name; the list now waits for the namespaces, then lists that job, shows why they could not be read, or asks for a scope.
- The dashboard's job page showed an idle permanent job's next run as a dot. It now names the schedule that fires it soonest and when, or says no schedule is set to fire it. A schedule paused until a time counts: it fires at its next occurrence when the pause ends by then. A pause that ends later, or an occurrence already past, leaves what it fires first to the misfire policy, so the page adds that the schedule may fire first when it resumes, or is overdue, before the soonest known firing, and with no firing known, says when it resumes or that it is overdue.
- The dashboard's job page read a permanent job 28 executions in as "attempt 28" and "fails permanently at 15", as if it were near its last try. `MaxAttempts` is each firing's budget and the execution number counts every firing, so the page now says "28 executions" and "28 started across all firings" and that each firing gets 15 attempts.
- Where the dashboard says controls are disabled on the host, on a job, a signal, a definition, the enqueue page, and the read-only mark, it now names the option that maps them: `EnableControls = true` in the `MapActa` options.
- The dashboard linked no icon, so a browser asked the site root for `/favicon.ico` and got a 404. The page now links its own, the Acta mark in the dashboard's accent, served with its other assets as `image/svg+xml`.
- A one-shot job that failed before it succeeded kept its failure count, so it read `succeeded` with `failureCount` 2, where the docs say a success resets it. A one-shot's success now resets it to 0, as a permanent job's does, and still counts as the recovery that resolves its alert.
- An explanation gave the job's newest failure as its `reason` whatever its status, so a job that succeeded on a retry explained as "Succeeded." beside the 503 that came before, in `jobs explain` and under the dashboard's headline. The reason is that failure only where it is why the job is there: a Failed job, and a Ready or Idle one that still counts it.
- An explanation named a worker by its deployment version, which every worker of a deploy shares, so `jobs explain` read "Last executed on worker 1.0.0." and the dashboard showed `1.0.0` as the worker holding the lease. `lastExecutedBy`, the Executing headline, the CLI's lease line, and the dashboard now name the worker by its ref with the version beside it, `wrk_... (version 1.0.0)`. The lease carries the version alone as `lease.workerVersion`, which replaces `lease.workerName`.
- The handler's failure warning named the job by its numeric id and read the same for a retry and a final failure: `Handler for job (print-label) id 11 threw; the attempt failed.` It now names the job by its ref, in `ActaJobRef` as the alert line does, and says what follows: `threw on attempt (2 of 5); the job retries in 30000ms.`, or `threw, and the job does not retry (...)` with the reason: a spent budget, an exception that is never retried, a retry past a Strict deadline, a retired definition, or a permanent job's spent firing. A worker that stops before writing the failure says so: `threw on attempt (2 of 5), and the worker stopped before writing the failure; the job is reclaimed after its lease expires.` The execution-timeout, aborted-attempt, and input-deserialization warnings name the job by its ref in `ActaJobRef` too, where they named its id. Log alerts that matched the old text must follow.
- A log sink that throws no longer drops or stops a worker's completions. A host's logger rethrows a provider's failure, and the worker let it out: a sink that threw while a batch's write kept failing dropped the batch unwritten, so handlers that had succeeded ran again after recovery; one that threw on a completion the job had moved past, after an external cancel or a lease another worker took, skipped the wakes and follow-ups of the rest of its batch; and one that threw on the finalizer's fault line ended the finalizer, which stopped the worker. The worker's claim loop, executors, finalizer, heartbeat, and schedule admitter now write every line through a logger that ignores a sink's failure.
- An automatic alert's message ended in two periods when the failure message ended its own sentence, as in `Attempt failed: Carrier refused order 2003.. Retrying.`, and the log transport printed an empty `runbook=` for a job with no runbook. Each sentence now ends once, and `runbook=` appears only with a runbook. The log lines spell the name `Acta`: the alert line starts `Acta alert` where it started `ACTA ALERT`, and the system jobs' lines start `Acta sys.alerts:`, `Acta sys.outbox:`, or `Acta sys.retention:`. Log alerts that matched the old prefix must follow.
- The CLI spelled a code two ways: `--json` wrote `succeeded` and `already-in-state`, while the plain lines of `info`, `status`, the controls, and `debug` wrote `Succeeded`, `AlreadyInState`, and `Completed`. Every line a person reads now writes the lowercase form the JSON and the API write, as `jobs events` already did; `--json` is unchanged. `jobs help` also lists exit code 130, which a run cancelled with Ctrl-C answers.
- `CalendarDefinition` in the OpenAPI document is one object, not a `oneOf` of one schema per kind, so generated clients read every kind. A union and an intersection, which have one shape, matched two of the per-kind schemas, so the clients generated for Go, Java, Python, and C# with the `httpclient` or `restsharp` library refused both, as a validator that applies `oneOf` strictly did.
- The OpenAPI document states each name's length cap where the server holds it: a path's namespace takes 64 characters and its job, schedule, calendar, tenant, tag, or signal name 128, and the name filters in a query string, which carried no pattern, take the same caps, the namespaces list's `nameContains` 64 and the definitions and calendars lists' 128. A client generated from it, or a validator, took a name the server then refused with 400.
- The dashboard ran words into the dots and brackets between them, since a space at the edge of a template block never reached the page: a job's last event read `job.failed· unhandled-exception· "Carrier refused…"`, a schedule's next evaluation `now ·scheduled`, a permanent job's attempts `latest firing(each firing gets 15 attempts)`, and a lease holder `wrk_...· version 1.0.0`. Each part now stands a space apart. The job page's Identity list labelled the input's format `Input`, above the Input section that shows the input itself; it now reads `Input format`.
- The dashboard's pager offered 200 and 500 rows a page, where the API serves at most 100 and answered either with 100. It offers 25, 50, and 100, and a link that asks for more opens at 100.
- On a host with one namespace, the dashboard's Schedules page kept its Job name filter disabled until a namespace scope was picked, and a link with a job name and no scope listed every schedule. It now looks in that namespace, as the jobs list does; with several, it asks for a scope, and such a link waits for the namespaces rather than listing every schedule.
- In a 1440 px window the dashboard's definitions table ran past its panel and cut off the Modified column, even for the first-job sample's two jobs. The name now takes the spare width and ends in an ellipsis before its jobs link when the panel is narrow, a long input or result type ends in one with the whole name in its tooltip, and the headers over the number columns wrap. A job that takes no input reads `none` there, as it does on the job page, where it read `NoInput`.
- The dashboard's job page, opened at a malformed ref such as `#/jobs/not-a-ref`, showed "jobRef is not a valid job ref." with a Retry button and "Update failed", though no retry could find it. It now says the job is not found, as it does for a ref that names no job, and so does an `id:<n>` on a host without `EnableNumericIdLookup`.
- The dashboard's jobs list read a job's failure count as a total, so a job restarted after three failed attempts that then failed three more showed `6 (3 failed)` with all six failed. The count is of failures in a row, which a success or a restart resets, so the cell now reads `6 (3 consecutive failures)`, as the job page's summary does, which now says `1 consecutive failure` where it said `1 consecutive failures`.
- The dashboard's timeline labelled a permanent job's executions `Attempt 21`, as if each were a retry against one budget. The number counts the executions of every firing, so the timeline, its filter, and the raw events table now say `Execution 21`, as the Executions tab and the page's header do.
- The dashboard's alert page showed a delivered alert's "Next attempt" a day out, as if its delivery were not done. Once a send is delivered or has failed for good, that instant is when an automatic alert still unresolved is sent again, every `AlertReminderInterval`, until it is resolved; the page now names it "Next reminder".
- The CLI wrote an instant with seven fraction digits, `2026-11-08T04:47:22.1720000Z`, in `jobs events`, `info`, and `explain` and in their `--json` output, where the API writes `2026-11-08T04:47:22.172Z`. Every CLI line and `--json` field now writes an instant as the API does, with no trailing zero digits.
- `jobs explain` capitalized a failure's reason and ended it with a period, so a handler that threw `carrier acme-post answered 503` read `Carrier acme-post answered 503.` under "Reason:". The reason is now printed as the handler wrote it.
- An explanation of a one-shot job that failed once its retries ran out read only "Failed.", in `jobs explain`, the API's `headline`, and the dashboard. It now says how: `Failed after 3 attempts.`
- The CLI's `--json` output escaped characters that matter only inside a web page, so `explain` wrote `\u0027jobs events\u0027` and `deploy` wrote a version as `1.6.1\u002Bb81d04e`. It now escapes only what JSON requires and writes `'jobs events'` and `1.6.1+b81d04e`; a JSON parser reads the same values as before.
- The log transport's `Acta alert` line wrote the alert kind as the C# member name, `kind=FirstFailure` and `ActaAlertKind` `FirstFailure`, where the API, the events, and the views write `first-failure`. It now writes the wire code. Log alert rules that matched `FirstFailure`, `ThresholdReached`, `FinalFailure`, or `Manual` must follow.
- The payload-contract drift warning always listed the input type and the input format, changed or not, and never the result's: a renamed input type read `(input type ShipOrder -> Shipping.ShipOrder, input format json -> json)`, and a changed result type read as an input that had not changed. It now lists only the parts that changed, the result type and format included.
- `jobs deploy` and `jobs migrate` ended each namespace with a bare count, `6 unchanged`. The line now names what it counts: `6 jobs unchanged`, or `1 job unchanged`.
- A worker start's refusal said `Run '<app> jobs deploy' from this build`, and a schema refusal `run '<app> jobs migrate'`, with a placeholder the reader had to fill in. Each now says it in words: run this app with the arguments `jobs deploy`, or `jobs migrate`, which from its project is `dotnet run -- jobs deploy`.
- The first-job guide promised a failure that is final and one that retries, but nothing in its app could fail: no route enqueued `print-label`, the printer was never offline, and the carrier always answered. Its generic-host variant printed nothing. The app now has `POST /labels/{trackingNumber}`, `POST /printer/offline` and `/printer/online`, and `POST /carrier/flaky`, which times out the carrier's next booking so `ship-order` retries about a minute later. The guide walks both failures through status, explain, and the dashboard, its test gains a retry fact, and the generic-host `Program.cs` prints the shipment's outcome.
- A finished job kept a next run time: a succeeded job its last due instant, and a cancelled delayed job the future time it would have run at, where `nextRunAtUtc` and `next_run_at_utc` are null for a job that waits on no time. Every landing in Succeeded, Failed, or Cancelled now clears it: a completion, a cancel and its descendants, a retire, and crash recovery that spends the last attempt.
- Resuming a paused job that was delayed to a future time, or in a durable sleep, ran it at once. A resume now returns the job to Ready with the next run time it kept, and runs it now only when that time has passed or the job was paused while Suspended on a signal or child wait. Such a job's next run is its wait's timeout, and run now, its handler sees a signal raised while it was paused or suspends again until that timeout. `RescheduleAsync` with no instant, the dashboard's Run now, stays the verb that runs a job at once.
- The SQLite operator views showed each `_utc` column as Unix epoch milliseconds, where PostgreSQL and SQL Server show a timestamp. They now show it as ISO 8601 UTC text with milliseconds and a `Z`, such as `2026-11-08T09:30:00.123Z`, which sorts and compares in time order; the column names are unchanged and the tables keep epoch milliseconds. A query that compared a SQLite view's instant with `unixepoch('now') * 1000` compares it with `strftime('%Y-%m-%dT%H:%M:%fZ', 'now')`.
- A host with `EnableControls` off left every write route unmapped, so `POST /jobs/{jobRef}/restart` answered `404 {"title":"Unknown endpoint."}` though the OpenAPI document lists it. Every write route is now mapped, and while controls are off each answers 403 with a problem whose detail says controls are disabled on this host and to set `EnableControls = true` in the `MapActa` options, or the `MapActaApi` ones on a host that maps the API alone. The local-only guard and the permission check still answer first, and the OpenAPI document states the 403 on every control.
- The API escaped characters that matter only inside a web page, as the CLI did, so a job page's explanation wrote `\u0027jobs events\u0027` and a version `1.6.1\u002Bb81d04e`. Every response body is now written with the encoder that escapes only what JSON requires, `JavaScriptEncoder.UnsafeRelaxedJsonEscaping`, as the CLI and the event details write; a JSON parser reads the same value either way. A problem document is written through the host's JSON options, whose default encoder is that one too.
- An explanation of a cancelled job had no reason, so `jobs explain`, the API's `reason`, and the dashboard's job header said only "Cancelled." It now gives the cancel's message, followed by the operator who cancelled it when the event names one, `duplicate order (by alice)`, read by the same event lookup that finds a failure. A job at the `Failures` recording level writes no cancel event, so its reason stays null.
- A handler DI cannot build, such as one whose constructor takes a service nobody registered, was retried for about four days under the default policy, every attempt failing on the same "Unable to resolve service" message. It now fails the job on its first attempt with the new `HandlerActivationException`, an `InvalidOperationException` whose message names the handler type and keeps DI's, which names the missing service, and DI's exception as its inner one. Like `NotImplementedException`, it is never retried (reason `non-retryable-exception`), so the final-failure alert fires and `jobs explain` names the missing service. An `InvalidOperationException` the handler throws itself still retries.
- A job that failed for good kept its `FirstFailure` alert, and its `ThresholdReached` one, open beside the `FinalFailure`, each saying the job was retrying and each reminded every `AlertReminderInterval`. The `sys.alerts` pass that raises a job's `FinalFailure` now resolves the job's open `FirstFailure` and `ThresholdReached` alerts, so the `FinalFailure` is its one open alert, and one of them not yet sent is suppressed, not sent.
- A log sink that throws no longer faults the Redis wakeup, a database call's retry, or a worker host's stop. The Redis wakeup's line for a failed subscribe or publish escaped the wait and faulted the claim loop; the warning a database call writes while tearing down a failed attempt took that failure's place, so a deadlock it would have retried failed instead; and the worker host's warning for a stamp past its shutdown budget, or a loop that faulted while draining, ended the stop before it cancelled the worker's loops. Each now writes through a logger that ignores a sink's failure, as the worker's loops do.
- Once a deploy step had deployed a namespace, every `MigrateOnStartup` start logged that it writes no definition or schedule there and to run the app with `jobs deploy`, even when this build was the version deployed there. The line now appears only when another version is deployed there. A start that declares a job with no definition there is still refused, naming it.

### Evidence

The engine was certified on `096ea16e5` with the Acta Verify release suite on PostgreSQL, SQL Server, and SQLite, reported in [`docs/reference/benchmark.md`](./reference/benchmark.md) and on [useacta.net/benchmark](https://useacta.net/benchmark), with four reruns of the one cell the run missed. The commits after it change the site and how Acta Verify frames the site's benchmark page, so the certified commit is `7c4dae04c` and the evidence stands for it.
- **Result.** Every correctness, fault, and chaos scenario passed on every database, every trial's ledger passed the certification checks, and every performance floor held but one. Sixteen SQL Server workers over two namespaces at 4,000/s offered missed in the run (p99 2.2 s against a 2.0 s target) and in the first rerun (the backlog grew 62.8 jobs/s, 40 allowed), then held in the three reruns after it. Every pass completed about 4,000 jobs a second; the misses come from short enqueue stalls, under Known limitations.
- **Chaos certification.** On the shipped lease timings, 1,000,000 jobs on PostgreSQL and on SQL Server with a worker killed every 5 s: 84 busy kills reclaimed on PostgreSQL and 81 on SQL Server. SQLite passed at 10,000 jobs, with 32 busy kills reclaimed.
- **Throughput.** Four PostgreSQL workers polling held 15,000/s offered in each of three 30 s passes; its 120 s confirmation missed on p99 (2.2 s), and the step down to 12,500/s held, completing 12,527 fully executed, durably completed jobs per second with p99 1.0 s. One worker, woken in process, completed 7,500 a second with p99 49 ms. SQL Server held 5,000 a second on four workers (4,999, p99 972 ms) and on one (5,007); SQLite held 250 on one, with p99 108 ms.
- **Drain.** Eight workers drained a backlog of 1,000,000 jobs at 73,864 a second on PostgreSQL and 42,768 on SQL Server (the steady rate on the database clock, median of three passes); one SQLite worker drained 100,000 at 8,267.
- **Compared with rc.8.** `acta-verify compare` sets no scenario beside rc.8's run, because the .NET runtime differs; the headline rates moved within a few percent.
- **useacta.net.** The homepage states 12,527 fully executed, durably completed jobs per second on four PostgreSQL workers. The benchmark report is a page of the site.

### Known limitations

- On SQL Server, sixteen worker processes at about 4,000 jobs a second see short enqueue stalls, up to about 0.4 s, mostly on SQL Server's throttle for inserts into the newest page of `jobs` and `jobs_state`. Throughput holds; an enqueue's p99 rises to between 0.5 s and 1.8 s in a run. [Known limitations](./known-limitations.md#storage-and-providers) name it.

## 1.0.0-rc.8

Tagged 2026-11-02. rc.8 fixes what the 1.0 readiness reviews found, queues SQLite's writes to one file in arrival order, stops Redis wakes reaching every process, and measures Acta Verify's trials as applications run them. The schema changes: reprovision, as every pre-1.0 release asks.

### What a consumer must change

**Drop and reprovision every database an rc.7 build provisioned**: the baseline is re-cut (`M20261031153619_init`), and nothing translates it. On PostgreSQL and SQLite, create a producer's outbox table again from `PostgresOutboxDdl.CreateScript()` or `SqliteOutboxDdl.CreateScript()`, which add the checks under Fixes; SQL Server's is unchanged.

**A retire leaves a recurring job's slot inert, and a newer build that registers the definition again resumes its schedules from now.** Before, a retire cancelled the permanent slot and cleared the schedules' cursors, and a reactivated definition kept both that way: its schedules never fired again. Now a retire settles a firing admitted and not yet claimed and returns the slot to `Idle`, keeps a paused or cancelled slot as the operator left it, returns the slot to `Idle` when an attempt already running succeeds or spends its budget, and writes `retired` into each schedule's `timing_fingerprint`, so the comeback registration is a retime: the next occurrence after it fires, and the retired interval is not caught up. Until then the slot refuses a manual firing. The retire gives the slot no retention deadline; purge it to remove it. Any other landing of an attempt running at the retire, a retry among them, is still cancelled ([known limitations](known-limitations.md)).

### Fixes

- A worker start that read a schedule before another host admitted its last occurrence no longer writes that occurrence back. Before, a deploy racing a finite calendar's final firing restored the admitted occurrence, and a per-occurrence schedule then failed on the root's deduplication key at every pass. Registration now writes a cursor only on a retime or when an orphaned schedule comes back, and a stale copy no longer bumps the schedule's version.
- An admission planned before a deploy changed a schedule's capacity or policies no longer applies. Before, a plan read while a per-occurrence schedule allowed two outstanding roots could admit the second after a deploy lowered `MaxOutstanding` to one, because the change moved no cursor and admission checked only cursor versions. Every schedule a plan read now goes with its declaration version, a slot member the pass left unchanged included, and a manual trigger checks its schedule the same way.
- A namespace suspension now holds an admission already planned. Before, an admission that read a due schedule before the suspension committed still admitted a firing or a fresh root into the suspended namespace, and a manual firing that read the namespace Active did the same. A suspension now takes the namespace's schedule lock, and admission and a manual firing check the namespace after it.
- Run now on a recurring job, `IJobs.RescheduleAsync` on an Idle or Paused slot with no firing outstanding, is rejected while its namespace is suspended. Before, it admitted a manual firing into the suspended namespace, and a worker claimed it; the reschedule now takes the namespace's schedule lock shared, as a schedule trigger does, and a slot whose firing was admitted before the suspension still moves its instant.
- The outbox table refuses a row the relay would mishandle, and the SQLite relay matches an id however a producer spelled it. On SQLite an id is 32 hex digits, with or without its dashes, in either case, and two spellings of one UUID are one row; before, they were two rows that one acknowledgement deleted together, and an id staged without dashes was claimed but never acknowledged. A delay or failure count must fit 32 bits, and on SQLite and PostgreSQL a priority must be 0 to 255, where a larger one stopped every claim batch that held it.
- The outbox table refuses a run instant the relay cannot read. On PostgreSQL it must lie between years 1 and 9999, so `infinity` is refused too; on SQLite it must be UTC text SQLite reads as written, with a space or a `T`, an optional fraction, and an optional `Z`, and the claim reads every such spelling as the same instant. Before, one such row written by a producer's own SQL failed every claim batch that held it, and a SQLite instant ending in `Z` was read in the host's local time.
- On SQLite, a steady flood of enqueues no longer starves the worker. SQLite has one writer, and its busy handler let each fresh enqueue in ahead of a claim that had backed off, so eight callers enqueueing as fast as they could held a worker near zero completions until they stopped. Writes to one SQLite file now queue in the process and run one at a time, in the order they ask. Acta Verify's overload case no longer runs on SQLite: one writer serves the enqueues and the worker alike, so an offer past what SQLite absorbs queues in the caller, not in the database.
- The rate-limit contract states what the meter enforces: at a steady rate, at most `R*(T+W)+B` admissions in any `T` seconds, `W` being the longest a booked turn is honoured late. Before, the guide promised `R*T+B`, which a delayed reservation admitted next to an on-time one could exceed.
- Acta Verify's chaos case reads inconclusive when its outbox producer staged less than its planned cohort, and records how many rows committed and why it stopped. Before, a producer that failed before its first commit left expected and delivered outbox work both zero, and the case could pass. rc.7's chaos evidence staged its whole cohort.
- A metrics listener that throws no longer stops a worker. Before, a listener that threw on an idle claim or wake-wait measurement ended the claim loop while the heartbeat kept the worker Active, so jobs piled up unclaimed. Every measurement now absorbs its listener's exception, and a worker loop that faults for any reason stops the worker's other loops and the host's other workers, so the host sees the fault.
- `explain` reads a job's header, steps, and checkpoints in one statement, so from one snapshot. Before, it read them in three, and a signal landing between them could pair a Suspended job with a wait already Set, so Explain reported no pending wait and offered a cancel for a job that was resuming.
- `IActaTestHost.Schema` reports the schema the runtime uses. Before, a SQLite host reported the name it offered its start callback, while its tables lived in `main`, so SQL written against `host.Schema` found no table.
- An event-recording override reaches a recurring job's slot at once. Before, the slot, one job that lives on, kept the recording it had until the next worker start registered the definition again, and a worker start racing the override could put the old recording back; ordinary jobs still keep the recording they were enqueued with. An override now takes the namespace's schedule lock, and the SQL Server table type `register_slots` loses `event_recording_code`: registration reads the recording from the definition row. A priority override reaches the slot at once too when it is Idle; a slot with a firing outstanding takes it at the next deploy that finds it Idle.
- A schedule waiting on its slot or on its outstanding limit is evaluated as soon as the firing settles. Before, the admitter heard of the settlement only at its next safety poll, so a `CatchUpAll` backlog or a per-occurrence schedule at `MaxOutstanding` admitted about one occurrence per `SafetyPollInterval` (1 s by default) however fast its jobs ran.
- A fleet woken through Redis no longer runs slower than the same fleet polling. Every enqueue published a namespace wake and every finished job a completion wake, and Redis delivered each message to every subscribed process, so sixteen worker processes offered 15,000 jobs a second received hundreds of thousands of messages a second: they completed a fifth fewer jobs than polling, and every write, enqueues included, stalled about a second at a time. rc.7 behaves the same; rc.8's Acta Verify is the first to measure it. A process now publishes a namespace's wake at most once per 10 ms, with one trailing publish for the wakes inside the window, and completion wakes travel on `{prefix}:done:`, which only a process waiting for a job's outcome subscribes to.
- The schedule admitter no longer runs on every enqueue. Each worker's admitter heard every wake of its namespace, so a stream of enqueues in the worker's own process, or arriving over Redis, ran an admission pass of four statements for every one or two jobs enqueued, with nothing to admit. It now wakes for a settled firing or a wake of every namespace, and when idle reads one row a second (the next evaluation and the database clock) instead of four statements.

### Evidence

The engine was certified on `5043b81fa` with the Acta Verify release suite on PostgreSQL, SQL Server, and SQLite, in one bundle reported in [`docs/benchmark.md`](./reference/benchmark.md) and on [useacta.net/benchmark](https://useacta.net/benchmark). The commits after it change only the docs, the site, the README, and three conformance specs that timed out on a loaded CI runner: the fast rate meter's late turn and Explain's one-snapshot read now retry until the specs' 60 s gate, and a job beside an enqueue flood has five seconds instead of two.
- **Measurement version 3.** A rate ladder's one worker runs in the measuring process, woken in process as one worker in an application is; more workers, drains, faults, and chaos keep worker processes. Each claim names how its workers learn of new work, and the four- and sixteen-worker scenarios have twins woken through Redis. A floor that holds is probed once at four times itself, and the report lists floors that held there under rates to raise. Compare refuses rc.7's bundles for the change.
- **Result.** Every correctness, fault, and chaos scenario passed on every database, every trial's ledger passed the certification checks, and every performance floor held.
- **Found by the evidence, fixed before the certified commit.** The release runs on `a2b1f66a5` and `63bd6946b` did not pass, and since the engine changed, the whole suite ran again on `5043b81fa` rather than a rerun of what had failed:
  - Sixteen worker processes woken through Redis completed fewer jobs than the same fleet polling, on PostgreSQL and on SQL Server: the Redis fix under Fixes (`f34dd0fe9`). The scenario's floors are 12,500/s on PostgreSQL and 4,000/s on SQL Server (`5043b81fa`).
  - SQL Server chaos could not start three replacement workers, because Acta Verify gave the run database its container's 2 s login timeout; it now has the drivers' 15 s (`d80d1c3a2`). The worker login timeout rc.7's notes put down to chaos running side by side was this one.
  - SQLite's three persisted steps completed 58.8/s against a floor of 60 set at their capacity; the floor is 40/s (`04a2100e9`).
- **Chaos certification.** On the shipped lease timings, 1,000,000 jobs on PostgreSQL and on SQL Server, 24 workers of 64 executors, a worker killed every 5 s for 7 minutes: 84 kills on PostgreSQL and 83 on SQL Server, every one of a busy worker whose work was reclaimed, with no failed replacement start; 16 ledger checks on each, with no violation. SQLite passed at 10,000 jobs on 3 workers, with 38 busy kills reclaimed.
- **Throughput.** Four PostgreSQL workers polling held 15,000/s offered in each of three 30 s passes; its 120 s confirmation missed on backlog (14,404 completed, p99 4.9 s), and the step down to 12,500/s held, completing 12,438 fully executed, durably completed jobs per second with p99 1.0 s. Woken through Redis, the same four held 15,000/s with p99 107 ms. One worker, woken in process, completed 7,500 a second with p99 72 ms. Sixteen workers over Redis held 12,500 on PostgreSQL (12,800, p99 787 ms) and 4,000 on SQL Server (4,073, p99 1.2 s). SQL Server held 5,000 a second on four workers and on one; SQLite held 250 on one, with p99 185 ms.
- **Drain.** Eight workers drained a backlog of 1,000,000 jobs at 73,211 a second on PostgreSQL and 43,243 on SQL Server (the steady rate on the database clock, median of three passes); one SQLite worker drained 100,000 at 7,856.
- **useacta.net.** The homepage states 12,438 fully executed, durably completed jobs per second on four PostgreSQL workers, and the million-job line points at this evidence. The benchmark report is a page of the site.

## 1.0.0-rc.7

Tagged 2026-10-31. rc.7 redesigns scheduling around an admission engine, fixes what an external review of rc.6 found, renames Acta's log fields, and drops dependencies. The schema changes: reprovision, as every pre-1.0 release asks.

### What a consumer must change

**`[JobSchedule]` is now `[Schedule]`.** Only the name changes: `JobScheduleAttribute` is `ScheduleAttribute`, and its arguments, defaults, and diagnostics are the same. Rename the attribute on each scheduled handler.

**`LockScope` is gone.** `JobContext.RunWithLockAsync` takes no scope: a handler lock is scoped to the job's namespace, as a concurrency slot and a rate meter are, so remove the argument. A `LockScope.Global` lock has no replacement; two namespaces that must serialize on one external resource keep those jobs in one namespace ([known limitations](known-limitations.md#execution-model)).

**Schedule overrides are gone.** A schedule's expression and time zone are code-owned: change them in `[Schedule]` and deploy. `ISchedules.UpdateOverridesAsync`, `POST /schedules/{jobNamespace}/{jobName}/{scheduleName}/overrides`, the dashboard's override editor, the `schedule.overrides-updated` event, and the `expression_override`, `expression_effective`, `time_zone_id_override`, and `time_zone_id_effective` columns of `schedules` and `schedules_view` are deleted. Read `expression` and `time_zone_id`. The schedules row's `change_message` is `pause_message`: it holds only the reason for the current pause and is cleared when the schedule leaves Paused; events keep the history.

**An interval schedule is whole milliseconds.** `PT1.0000001S` is `ACTA0122` at compile time and an error at registration, since an occurrence is stored at millisecond precision on every provider and a finer interval would make two ticks one instant. `PT1.5S` is fine.

**A job's kind is stored.** `jobs.job_kind_code` says whether a row is `ordinary` or the `permanent-slot` of a scheduled definition, and `ux_jobs_slot` allows one slot per definition; `jobs_view` carries it as `job_kind` and `job_kind_code`. Registration creates and finds the slot by its kind, and the worker reads the kind from its claim; neither guesses any more from a deduplication key that looks like a job name or from the schedules a row happens to own.

**A schedule's state row says when and why the engine next looks.** `schedules_state.last_advanced_occurrence_at_utc` is gone: no decision read it, and the ledger's `schedule.admitted` and `schedule.skipped` events carry every decision's range. The row gains `next_evaluation_at_utc`, `evaluation_status_code` (`scheduled`, `waiting-for-capacity`, `exhausted`, `evaluation-error`, `slot-unavailable`), and a `version` the admission engine compares and sets. `schedules` gains `interval_anchor_at_utc` (an interval steps from its first registration and never drifts), `misfire_grace_seconds` (60), and `timing_fingerprint`. `ListSchedulesItem`, `GET /schedules`, and `schedules_view` drop the last-advanced instant and carry the next evaluation and the evaluation status. Jobs gain the status `idle`, which a scheduled job's slot holds between firings.

**A handler reset keeps the scheduler's firing envelope.** `checkpoints` gains the kind `firing` (one `sys.firing` slot per scheduled job, Pending while a firing is outstanding and settled with `succeeded`, `failed`, or `cancelled`), which `ctx.ResetStateAsync` leaves in place and `GetCheckpointsAsync` omits: it is the scheduler's record of which schedules admitted the running firing, not the handler's state.

**A schedule is addressed by its path, and the slot job has no key.** `ScheduleLookup` is `(JobNamespace, JobName, ScheduleName)`, resolved through the definition to its permanent slot (`ux_jobs_slot`); the slot's `deduplication_key` is NULL, so `IJobs.GetJobIdAsync(JobLookup.ByDeduplicationKey(ns, jobName))` no longer finds it, and an ordinary root enqueued with the job's name as its key coexists with the slot instead of blocking the worker's start. Find a slot through `GET /schedules` (each item carries the slot's job ref) or the dashboard.

**A scheduled definition says what a failed firing does to its schedules.** `[Job(FiringFailurePolicy = ...)]` is stored as `definitions.firing_failure_policy_code` and read back on `GetDefinition` and `definitions_view`: `continue` (the default) leaves the schedules scheduled, and `pause-scheduling` pauses every active schedule of the definition, with the pause message naming the reason, on the completion or the reclaim that spends the firing's budget; the pause is audited as `schedule.paused` with reason `firing-failed`, and an operator resumes each schedule as usual. A handler's own fail or cancel is not a failed firing: it stops the slot.

**Two more catch-up strategies, and an occurrence can expire.** `MisfireStrategyCode` gains `CatchUpLatest` (30: the latest missed occurrence fires however late, the earlier ones coalesced into it) and `CatchUpAll` (40: every missed occurrence fires in order, one per settlement, within the schedule's capacity); `Skip` and `CatchUpOnce` keep their codes and meaning. `[Schedule(ExpireAfter = "1h", ExpireAction = ScheduleExpireActionCode.Discard)]`, stored as `schedules.expire_after_seconds` and `schedules.expire_action_code` (both or neither, `ck_schedules_expire_pair`), decides occurrences older than the age without work, audited as `schedule.skipped` with the reason `expired`; `Pause` also pauses the schedule with the reason. `EvaluationStatusCode` gains `resumed` (60), which a resume writes so the next evaluation expires the stale backlog once without pausing again. The generator reports an incomplete expiration as `ACTA0126` and an undefined misfire strategy as `ACTA0124`. `ListSchedulesItem`, `GET /schedules`, and `schedules_view` carry the expiration pair.

**A schedule can take its occurrences from a calendar, and any schedule can be limited to open hours.** `[Schedule("business-day", Calendar = "settlement-days")]` binds an occurrence calendar by name, `[Schedule(..., Availability = "office-hours")]` an availability calendar whose `[StartUtc, EndUtc)` windows filter any source: an occurrence outside them is omitted, never shifted. A name resolves afresh at every evaluation and preview, in order: a calendar declared in the process, then the namespace's catalog, then the shared catalog in `sys`. A code calendar is a class marked `[Calendar("settlement-days")]` implementing `IActaCalendar` (the first occurrence after an instant, UTC in and out, null when none remains) or `IActaAvailabilityCalendar` (the window at or after an instant), discovered by the generator into the manifest and created through DI at worker start; `IActaBuilder.AddCalendar(name, implementation)` and `AddAvailabilityCalendar` register one built from data at startup. Code calendars have no versions: a changed one takes effect at the next evaluation, where an occurrence the calendar no longer produces is skipped with the reason `source-changed` and the cursor moves on. `ScheduleExpressionKindCode` gains `calendar` (30; `expression` holds the calendar's name), and `schedules` gains `availability_calendar_name`, carried by `ListSchedulesItem`, `GET /schedules`, and `schedules_view`. A schedule stores the names it binds and nothing about where they resolved. The timing fingerprint covers the names, not where they resolve, so a calendar that moves between code and the catalog keeps the cursor, and the `source-changed` skip heals an occurrence the new source no longer produces. Registration only checks that every name resolves: a name nothing resolves fails the worker start by schedule name, and at evaluation parks the schedule as `evaluation-error` with the reason logged. The generator reports an incomplete source as `ACTA0127` and an incomplete calendar declaration as `ACTA0128`. A preview resolves a code calendar in the host that answers, and on a host without it throws `CalendarUnavailableException`, a 409 problem over HTTP. An `ExpireAfter` that is no duration is reported against `[Schedule]`, not `[Job]`.

**A calendar catalog, per namespace and shared.** `IActaOperations.Calendars` keeps calendar families as data: `calendars` holds one immutable version per row (`calendar_role_code` occurrence or availability, fixed per family; a JSON `definition`; `content_hash`; `calendar_status_code` draft, published, superseded, or archived; `ux_calendars_namespace_name_version`; one published row per family under `ux_calendars_current`), read through `calendars_view`. A family lives in a namespace or in `sys`, the shared scope every namespace binds, and a name belongs to one scope. `SaveDraftAsync` saves the next version against the latest the caller saw (creating a namespace no worker has run in yet), `PreviewAsync` forecasts a version beside the current one with the bound schedules and their overdue flag, `PublishAsync` makes a draft current and retimes every schedule that names the family in its scope (none when the process declares the name in code, which resolves before the catalog) in one transaction under the affected namespaces' schedule locks, its cursor seeded from the new version, refusing while a schedule holds an undecided overdue occurrence unless the caller chooses `OverdueDecisionCode.Discard`, which audits the range as `schedule.skipped` with the reason `retimed`, and `ArchiveAsync` retires a family no live schedule names. Definitions are declarative JSON, validated by path: availability kinds `weekly-availability`, `union`, `intersection`, `subtraction`; occurrence kinds `explicit-instants`, `daily-local-time`, `business-day`, `at-opening`, `union`. Events: `calendar.draft-saved`, `calendar.published`, `calendar.archived`, and `schedule.retimed` per bound schedule. `ListAsync` lists one namespace's families with the shared ones, or every namespace's when `JobNamespace` is null. Over HTTP: `GET /calendars`, `GET /calendars/{jobNamespace}/{calendarName}` (`?version=`), `GET /calendars/{jobNamespace}/{calendarName}/preview?version=`, and the controls `POST .../drafts`, `.../publish`, and `.../archive` (authorizer verbs `calendars.drafts`, `calendars.publish`, `calendars.archive`), whose responses share `ICalendarControlResponse`.

**Scheduling reports itself on the `Acta` meter.** Six instruments join it, each tagged by namespace: `acta.schedule.decisions` counts what each admission pass applied, tagged by decision (`admitted`, `skipped`, `expired`, `blocked`, `exhausted`, `error`); `acta.schedule.lag` records how far past its nominal instant an occurrence stood when admitted; `acta.schedule.due.age` records how long past its evaluation instant each due schedule stood when a pass read it, so its maximum is the overdue frontier; `acta.schedule.pass` records a pass's wall time and `acta.schedule.stale` counts the plan groups another host moved first; `acta.firing.start.delay`, tagged by job name too, records the time from a firing's admission to the attempt that first ran it, by the worker's clock.

**A reschedule runs a recurring job now.** `IJobs.RescheduleAsync` takes a nullable instant, null meaning now, and `POST /jobs/{jobRef}/reschedule` accepts an empty body; the dashboard's job page gains a Run now control beside Change run time. On an `Idle` permanent slot, or a Paused one with no firing outstanding, the reschedule is a manual firing at the instant (a `sys.firing` envelope of kind `manual`, a fresh failure budget), and the slot returns to `Idle` when it settles; a slot mid-firing keeps its firing and moves its instant. As at rc.6, a reschedule to now runs the job.

**A scheduled definition can deliver each occurrence as a fresh root.** `[Job(ScheduledDelivery = ScheduledDeliveryCode.PerOccurrence)]`, stored as `definitions.scheduled_delivery_code` and immutable once registered, replaces the permanent slot with one ordinary root job per admitted occurrence: `jobs.schedule_id` names the admitting schedule (`jobs_view` carries it, and the operator guide's capacity-drift recipe reads it), the root's input is the definition's default input, which registration now stores as `definitions.default_input_format_id` and `definitions.default_input` so any host admits it, and its deduplication key is `sys.occurrence.{schedule_id}.{ticks}`. `[Schedule(MaxOutstanding = 1, FullBehavior = ScheduleFullBehaviorCode.Wait)]` (`schedules.max_outstanding`, `schedules.full_behavior_code`) bounds a schedule's unsettled roots, counted in `schedules_state.outstanding_count`: every terminalization releases one, a restart of a finished root re-charges or is Rejected, a manual trigger admits a charged root, and a `Permanent` definition's schedules allow exactly 1 (`ACTA0124`, `ACTA0125`). A per-occurrence schedule's skip and ended pause are audited against the definition (`entity_code = definition`). `schedules.job_id` is NULL for such a schedule; `GetDueSchedules`, `ListSchedules`, `schedules_view`, `GET /schedules`, and the dashboard carry the delivery and capacity fields; the claim projection carries `schedule_id`; and `complete_executions` gains `p_has_schedule` on PostgreSQL.

**Scheduling is admission-driven, and a scheduled job's slot is `idle` between firings.** The admission engine, one loop per worker namespace, evaluates each schedule when it is due, admits one firing per slot per pass with every due schedule coalesced into it, moves the cursor at admission, and writes the firing's envelope to `sys.firing`; the claim then runs the slot like any job, and completion settles the envelope and wakes the schedules that waited for it. The slot carries no cursor of its own: it is `idle` with no `next_run_at_utc` until a firing is admitted, `ready` while one is, and `idle` again when it settles. A firing retries under `MaxAttempts` like a one-shot, with the count zeroed at each admission; a spent budget returns the slot to `idle` with the envelope `failed` and the attempt's `job.execution-failed` event, never `job.failed`, and a reclaim does the same for a lost attempt. `JobContext.TriggeringSchedules` (name, occurrence, time zone, covered-through) and `JobContext.FiringId` replace `TriggeringScheduleNames`. `job.recurring-rolled-over` is gone; the decisions are `schedule.admitted`, `schedule.skipped`, and `schedule.retimed`. Registration never moves a slot: a new slot is `idle`, a redeploy with an unchanged schedule changes nothing, and a changed expression, time zone, or interval anchor retimes the schedule, discarding the old timing's undecided occurrences. Pausing a schedule no longer pauses or re-arms the slot; resuming one puts it in front of the admitter at once with its cursor kept, and the misfire policy applies at the next pass. `TriggerNowAsync` admits a manual firing on an `idle` slot and is rejected otherwise. A job pause, cancel, restart, and resume accept an `idle` slot; a restart is rejected while a firing is outstanding, and a restart or resume with none returns the slot to `idle`. A permanent slot is purged only by deliberate decommission: `idle`, `failed`, or `cancelled`, no firing outstanding, and no live schedule of a live definition pinning it. A retire cancels an `idle` slot with retention and settles its envelope.

**A schedule has its own identity.** `schedules` is keyed by a new `schedule_id`, unique on `(definition_id, schedule_name)`, and `schedules_state` is keyed by it alone, so a cursor row no longer carries the slot job and the name. `schedules_view` leads with `schedule_id`. Registration keeps a schedule's identity across deploys; a renamed schedule is a new one. The HTTP and .NET surfaces are unchanged (a schedule is still addressed by `namespace/job/schedule`), but a `GET /schedules` continuation cursor from an earlier build is invalid: start the page again.

**A typed wait or result read refuses a job whose definition returns another type.** `JobHandle<T>.WaitAsync`, `WaitAsync<T>`, and `RunAndWaitAsync<T>` throw `InvalidOperationException` on their first read of a job whose registered definition produces a result other than `T`, or none, whatever its outcome. `JobHandle<T>.GetResultAsync`, `GetResultAsync<T>`, and a handler's typed child result read throw instead of decoding such a job's stored result, in the same round trip. Before, a deduplication key shared across definitions handed back the other definition's job, and its wait decoded the foreign result leniently: success, with defaults in the missing members. A job this process does not register decodes as before.

**`JobOutcome.TerminalStatus` is `Status`, and a failed wait names the job by its ref.** An outcome's status is the job's last observed one, which is `Ready` or `Running` when `IsTimedOut` is set, so the member no longer claims it is terminal; `IsSuccess`, `IsFailed`, `TryGetValue`, and `ValueOrThrow` behave as before, and there is no alias. `JobFailedException` gains `JobRef`, its constructor is `(long jobId, JobRef jobRef, JobStatusCode terminalStatus)`, and its message, the wait-timeout `TimeoutException`, and `ValueOrThrow` identify the job by that ref, the one the dashboard and the HTTP API address, instead of the numeric id. Rename the member at every read.

**Every log field Acta writes is renamed, and saved log queries must follow.** Each field carries the `Acta` prefix so none can clash with an application's own: the job scope on every handler line is `ActaJobId`, `ActaJobName`, `ActaNamespace`, `ActaExecutionNumber`, `ActaWorkerId`, and `ActaCorrelationKey`. Numbers are `long`. `Operation`, `Outcome`, `Reason`, `Count`, and `SubjectRef` are gone, because each meant something different on different lines; their values now read in the message or in `ActaDetail`. The `ACTA ALERT` line carries `ActaAlertRef`, `ActaJobRef`, and `ActaAlertKind`. Acta no longer logs a line per completed job, nor any Debug line. The operator guide's "Logs" section shows how to quiet a failure storm.

**Native AOT with a multi-parameter handler:** declare the input record yourself. The developer guide used to say to add the generated `Args` record to your JSON context, which cannot work. System.Text.Json's generator never sees a generator-emitted type.

### Additions

- `IActaTestHost` gains `ForceScheduleDueAsync(ScheduleLookup)` and `AdmitOnceAsync(namespace)`, so a test drives a scheduled job the way it drives a one-shot: force the schedule due, admit once, run once, with no admitter loop and no sleep. `ActaRunStatus.Completed` now says what a slot's success does: the slot returns to `Idle`.
- The OpenAPI reference gives every operation an id derived from its route, `GetJobsByJobRef` or `PostJobsByJobRefPause`, the same under any mount; every control lists the mount's confirmation header with its one value; `POST /jobs` documents its `Location` header on 201 and 200 and carries a request example, as does a tag upsert; and the document's description states the cursor paging. The generator writes one document per mount, a read-only mount's without the controls. ASP.NET endpoint names stay unset.
- `POST /jobs` takes `lane`, `concurrencyKey`, and `tags` (`[{ "name": "source", "value": "dashboard" }]`, the value optional), the metadata `IJobs.EnqueueAsync` already took, under the same rules and defaults; an omitted member behaves as before. The dashboard's enqueue form shows the three fields and checks them before sending.
- The enqueue form checks the deduplication and correlation keys as they are typed, at the server's limits, and its job picker lists every definition, past the hundred-row page.
- Every `ACTA01xx` diagnostic carries a help link to its section of `docs/diagnostics.md` at the commit the package was built from: the cause, the fix, and the smallest example that clears it.
- `docs/first-job.md` follows one job end to end, reading its typed result, telling a final failure from a retry, asking why, cancelling, and waiting with a timeout, then tests it on SQLite; and `docs/README.md` indexes the docs by task.
- Explain says when a recurring job's slot has a firing outstanding, which is why a restart or a trigger is rejected.

### Fixes

- A parent whose bounded child wait expired cancels the child and its subtree only while its attempt still holds the parent. Before, an attempt that lost the parent after its wait expired could cancel a child that a newer attempt had restarted and was waiting on.
- A new outbox operator command never replaces a pending one that a relay pass has planned. Before, a relay that died between a discard's delete and its audit event, followed by a park past `WorkerDeadAfter`, erased that deletion's only evidence.
- A wake's metric listener or logger that throws no longer fails the operation that published it. Before, a throwing listener made `CancelAsync` throw after the parent's cancel committed, and the children kept running.
- `jobs.EnqueueAsync(new EnqueueJobRequest(...))` and its transactional twin compile with the token left out. Before, they were ambiguous with the generic overload (CS0121).
- `JobContext.ExecutionNumber` no longer claims to be an idempotency key. It changes on every retry.
- The handler warning says the attempt failed, not that the job did: it is written before the retry decision, and a job or a recurring firing within budget re-arms. A recurring job's slot returns to Idle only once its firing has spent the budget. Log alerts that matched "transitioning to Failed" must follow.
- The llms.txt webhook sample no longer records a failed delivery as sent: it calls `EnsureSuccessStatusCode`, so a 500 retries.
- The dashboard's jobs list offers the statuses Succeeded and Idle; its "Done" option sent a status the server rejected. A per-occurrence schedule's page shows its history instead of loading for ever, and the schedules list no longer flags a schedule waiting behind its running firing as overdue.

### Dependencies

- The payload-formats concept no longer uses MessagePack; its two custom formats need no package.
- The explicit SourceLink package is gone, because the .NET SDK ships it. The Microsoft.OpenApi pin is gone, because AspNetCore.OpenApi now requires a safe version itself.
- Meziantou.Analyzer is gone. src logs through source-generated `[LoggerMessage]` classes, and `LogVocabularyTests` holds their fields.

### Evidence

The engine was certified on `e294a8b91` with the Acta Verify release suite on PostgreSQL, SQL Server, and SQLite, in two bundles reported in [`docs/benchmark.md`](./reference/benchmark.md) and on [useacta.net/benchmark](https://useacta.net/benchmark). The commits after it change only Acta Verify and the docs.
- **Acta Verify 2.** Each scenario is a written file stating its question, workload, topology, written rates, and target, and the release suite runs every one: 76 scenarios. Performance runs one database at a time on a quiet box, then correctness and faults on all three at once, then chaos one database at a time. A rate holds by rc.6's criteria; each scenario's first written rate is a floor the release suite requires to hold. The floors come from a calibration run of every performance scenario on this machine the same night.
- **Result.** No scenario failed safety or liveness on any database, and every trial's ledger passed the certification checks.
- **Found by the evidence, fixed before the certified commit.** Calibration found one hot lane running about one job a second, where rc.6 ran 80: rc.7's schedule admitter waited on the claim loop's auto-reset wake and took the wakes a lane promotion sent. The admitter now has a wake of its own (`329b5fa7e`), and the lane runs at rc.6's rate again.
- **Reruns.** The release run could not judge four scenarios, for reasons in Acta Verify. `54ddd670e` fixes them, and the rerun against the same engine passed on every database:
  - Overload, then recover offered PostgreSQL and SQL Server less than one worker absorbs, so no backlog grew; it now offers 13,000/s and 8,000/s.
  - One hot concurrency key on SQL Server held 1/s with a flat backlog, but p99 was 12.7 s against a 10 s target set from shorter calibration windows; the target is now the 30 s window.
  - Ten children on SQLite missed its 10/s floor on backlog noise; its floor is 2/s.
  - Chaos on PostgreSQL and SQL Server ran side by side and starved the host into a query timeout and a worker login timeout; chaos now runs one database at a time, as rc.6's did.
- **Chaos certification.** On the shipped lease timings, 1,000,000 jobs on PostgreSQL and on SQL Server, 24 workers of 64 executors, a worker killed every 5 s for 7 minutes: 84 kills on PostgreSQL, every one of a busy worker whose work was reclaimed, and 83 on SQL Server, 82 of them busy and reclaimed, where one replacement's start failed and its second start ran; 16 ledger checks on each, with no violation. SQLite passed at 10,000 jobs on 3 workers in both runs, with 30 and 44 busy kills reclaimed.
- **Throughput.** Four PostgreSQL workers held 15,000/s offered in each of three 30 s passes; its 120 s confirmation missed on p99 (3.1 s), and the step down to 12,500/s held, completing 12,430 fully executed, durably completed jobs per second with p99 1.0 s. One worker completed 10,017 a second (rc.6: 7,680). SQL Server held 5,000 a second on four workers and on one; SQLite held 50 on one.
- **Drain.** Eight workers drained a backlog of 1,000,000 jobs at 70,085 a second on PostgreSQL and 42,543 on SQL Server (the steady rate on the database clock, median of three passes); one SQLite worker drained 100,000 at 4,907.
- **useacta.net.** The homepage states 12,430 fully executed, durably completed jobs per second on four PostgreSQL workers, and the million-job line points at this evidence. The benchmark report is a page of the site.

### Known limitations

- A requeue command replayed by a relay pass that stalled across another pass finishing it can requeue a row quarantined again since, once, with no event.

## 1.0.0-rc.6

Tagged 2026-10-26. Upgrading from rc.5 takes the changes below.

### What a consumer must change

**Drop and reprovision every database an rc.5 build provisioned**: the baseline is re-cut, and nothing translates it.

**The whole model now speaks one semantic vocabulary.** Tables: `runtimes` is `jobs_state`, and `schedules_state` is new (the schedule cursor split below). Columns carry qualified names: `<entity>_id` identities, domain-qualified codes (`job_status_code`, `schedule_status_code`, `worker_status_code`, ...), `event_recording_code` replaces `audit_level_code`, `max_concurrent_executors` replaces `max_concurrency`, `host_name` replaces `host`, tags attach by `entity_code`/`entity_id` with `tag_name`/`tag_value`/`tag_value_search`, and steps store `failure_code`/`failure_message` with their own `StepFailureCode` family. Every index, check, routine, table type, and view follows; SQL that reads base tables or views needs the new names.

- View changes operators will hit first: `jobs_view` raw code columns are `job_status_code`/`job_priority_code` (decoded `status`/`priority` stay); `schedules_view` exposes `schedule_name`, `next_occurrence_at_utc`, `last_advanced_occurrence_at_utc`, and `change_message`; `workers_view` has `max_concurrent_executors` and `host_name`; `tags_view` has `entity_kind`/`entity_code`/`entity_id`; `definitions_view` drops the effective-as-bare convention — the bare policy column is the declared default, with explicit `_override` and `_effective` variants; `definitions_view.definition_name` replaces `job_name`.
- `events` is a compact generic ledger: fifteen typed columns on the `(entity_code, entity_id)` subject pair. One outcome event per attempt replaces `job.execution-finished` plus its status triple: `job.execution-succeeded`, `job.execution-failed`, `job.execution-orphaned`, `job.execution-yielded`, and terminal `job.failed`. The actor, from/to status, execution status, and reason columns are gone — causes live in the event code and the JSON `details` payload (`details_format_id`/`details` pair, same convention as input/result/value); human text is `event_message`. Events no longer store `job_ref`: joins supply refs while the row lives, and an explicit purge leaves one `job.purged` tombstone whose details snapshot the ref and correlation key once.
- `events_view` has the new shape (`entity_kind`, `entity_id`, `event`, `execution_number`, `duration_ms`, `event_message`, `details_text`); `GET /events` items expose `eventId`, `entityKind`, and `entityId` (the one deliberate numeric identity on the wire — the subject survives row deletion), and the `actorCode`/`reasonCode` filters are gone.
- Schedules split: `schedules` keeps the declaration and operator lifecycle (status, pause, `change_message`, `version`); `schedules_state` holds only the cursor. A fire advances the cursor without bumping the config `version`, so an operator's `expectedVersion` is no longer invalidated by a running schedule. Orphaned and retired schedules carry a NULL cursor; `GET /schedules` with `liveOnly=false` lists them, the default live list does not.
- Wire renames: `maxConcurrency` → `maxConcurrentExecutors`, `host` → `hostName` (workers); `nextRunAtUtc` → `nextOccurrenceAtUtc` and `lastRunAtUtc` → `lastAdvancedOccurrenceAtUtc` on schedule items and control responses; `nextRunsUtc` → `nextOccurrencesUtc` (preview); `auditLevel*` → `eventRecording*` (definitions and overrides); the CLI explanation's `steps[].state` is `steps[].status`. Job-level `nextRunAtUtc` keeps its name: a run is a scheduled instant.
- .NET: `[Job(EventRecording = ...)]` replaces `AuditLevel`; `TagScopeCode` is replaced by the shared `EntityCode` (all entities, numbered alphabetically by tens); `EventReasonCode`, `ActorCode`, and `ExecutionStatusCode` are gone; schedule records speak occurrence vocabulary.
- SQL Server table types drop `_batch` (`enqueue_jobs`, `enqueue_tags`, `complete_executions`, `register_definitions`, `register_slots`, `register_schedules`) and their columns take full names; the `enqueue_job`/`enqueue_jobs` routine tag parameters are `@p_tags` / `p_tag_name`/`p_tag_value`/`p_tag_value_search`, with `p_job_priority_code_override`, `p_parent_job_id`, and `p_lane_name`.
- `PurgeAsync` can now answer a blocked condition (`JobPurgeBlockedException`, HTTP 409): a job whose alert-required events the alerts projector has not consumed cannot be purged until it runs; automatic retention defers those jobs the same way.

- `JobDescriptor` loses `InvocationKind`, `RequiresJobContextParameter`, and `RequiresCancellationToken`, and `JobInvocationKind` is gone: the generated invoker already carries those facts. Only code that builds descriptors by hand changes.
- `JobStatusCode.IsClaimable` is gone: compare the status with `JobStatusCode.Ready`.
- `JobStatusCode.IsActiveExecution` is gone: compare the status with `JobStatusCode.Executing`.
- `StepStatusCode.IsTerminal` is gone: a step is terminal when it is `Succeeded`, `Exhausted`, or `Interrupted`.
- `JobOutcome.IsCancelled` is gone: check `TerminalStatus == JobStatusCode.Cancelled` on an outcome that is not `IsTimedOut`.
- `ParallelOutcome.GroupName` and `MapOutcome<TKey>.GroupName` are gone, with their constructor parameters: the handler already holds the name it passed.
- The `ParallelOutcome` indexer is gone: read a branch as `outcome.Branches["branch-name"]`.
- `IAlertTransportRegistry` is internal: register an `IAlertTransport` and the alert job resolves it by its `TransportKind`.
- `ITags.ReplaceAsync`, `UpsertAsync`, and `RemoveAsync` lose their `reasonMessage` and `actor` parameters, which no tag write ever recorded.
- `INamespaces.ListNamesAsync`, `ListNamespaceNamesQuery`, and `ListNamespaceNamesResponse` are gone: call `ListAsync` and read each item's `JobNamespace`.
- `POST /jobs/{jobRef}/purge` takes an empty body: a `reasonMessage` member now answers 400, since purge never recorded it.
- `GET /jobs/{jobRef}/detail` drops the top-level `tenantName`: read `job.tenantName`.
- `CodeManifests.MarkdownReport` is gone: the code families are documented in `docs/reference/code-families.md`, and `CodeManifests.All` stays.
- A job's input and output type names must be printable ASCII and at most 512 characters: registration refuses others, and the generator reports ACTA0103 at compile time.
- `TagMutationAction` is gone: tag writes answer `ControlAction` (`Applied` or `NotFound`), with the same wire values.
- `JobAttribute.Tags` is gone; it never had an effect.
- `ActaEndpointOptions.ControlConfirmationHeaderValue` is gone: the confirmation header's value is always `true`, and only its name is configurable.
- `ExecutionStatusCode.ChargesFailureBudget` is gone: a `Failed` attempt charges the budget only when it retries, which the status alone cannot say.
- `JobPayload.FromBytes` and `CopyBytes` throw `ArgumentException` for json bytes that are not valid UTF-8 or hold a NUL byte; binary and custom formats are unaffected.
- `JobAttribute.RecurringResultCap` and `JobDescriptor.RecurringResultCap` are gone: a job stores one result, and a handler that wants more history keeps it itself.
- `ActaJobs.SysOutbox()` returns `JobCall<NoInput>`: the outbox relay returns no result and keeps its last tick's counts in the slot's `outbox-status` variable.
- `jobs_view` replaces `last_result_execution_number`, `last_result_format`, `last_result_text`, and `last_result_created_at_utc` with `result_format` (`none` when there is no result) and `result_text`.
- `tags_view` has no namespace columns: join `jobs_view` for a job tag's namespace.
- The job explanation's `view-result` action is gone.
- `events_view.worker_id` is 0, not NULL, for an event no worker wrote; `worker_ref` stays NULL for it.
- A ref prints as its prefix and the Guid's 32 lowercase hex digits, such as `job_01a14f4e954e7bf68ac609f3fcad8e3d`, and parses only in that form, with the hex in any casing. The Crockford form, a dashed or bare Guid, and an uppercase prefix no longer parse, and the HTTP routes answer 400 for them. `job.purged` names the job the same way.

**Typed enqueue answers a handle, and payloads are JSON or bytes.**

- A typed enqueue or a call answers `JobHandle`, a record deriving from `EnqueueJobResponse` that adds `GetStatusAsync`, `WaitAsync`, `GetResultAsync`, `CancelAsync`, and `ExplainAsync`; a result job's call answers `JobHandle<TResult>`, and its result type is checked before the enqueue. A `ValueTask<EnqueueJobResponse>` variable or wrapper becomes `ValueTask<JobHandle>`. A test double of `IJobs` returns `new JobHandle(jobs, jobId, jobRef, action)`.
- `IJobs.WaitAsync(job, timeout)` and `WaitAsync<TResult>` wait on any job; `IJobs.GetHandleAsync(jobRef)` rebuilds a handle; `JobOutcome` carries `JobRef`. `RunAndWaitAsync` throws when its job is purged while it waits, instead of timing out as `Ready`.
- `ScheduleAsync(input, TimeSpan)` and `ScheduleAsync(input, DateTimeOffset)` enqueue one job for later, with call and transactional forms.
- A manifest's job members are factories instead of `JobContract` properties: `ShippingJobs.ShipOrder(order)` returns the job's `JobCall`, which `EnqueueAsync` and `ScheduleAsync` take with a `configure` callback for options and `RunAndWaitAsync` with its `JobExecutionOptions`, so `jobs.EnqueueAsync(ShippingJobs.ShipOrder, order)` becomes `jobs.EnqueueAsync(ShippingJobs.ShipOrder(order))` and a no-input `ShippingJobs.Sweep` becomes `ShippingJobs.Sweep()`. The contract overloads of `EnqueueAsync`, `RunAndWaitAsync`, and `ScheduleAsync` are gone, with the conversion from `JobContract<TInput, TResult>` to `JobContract<TInput>`.
- A handler may take several input parameters before `JobContext` and `CancellationToken`, which used to be ACTA0103: they travel as one generated record, `ShippingJobs.{Job}Args`, stored as JSON keyed by the parameter names. Such a handler cannot carry `[JobSchedule]` (ACTA0123), an interface parameter other than a collection is ACTA0103, and a Native AOT app registers the record in its `UseJsonPayloads` context.
- The text payload format is gone: a typed value with no explicit format is JSON unless it is `byte[]` or `ReadOnlyMemory<byte>`, scalars included, so a scalar handler's stored input reads `"order-42"` or `42`. `JobPayload.Text`, `JobRequestBuilder.Text`, `JobPayloadFormat.Text`, and `TextJobPayloadSerializer` are gone; `JobPayload.Json(string)` and `JobRequestBuilder.Json(string)` replace them without reflection. `[Job(Format = "text")]` no longer compiles (ACTA0132).
- Under reflection-free Native AOT, Acta supplies JSON metadata for the standard scalars; an enum input or result goes in the app's `UseJsonPayloads` context like any other type. JSON has no NaN or Infinity, so serializing one throws at enqueue.
- A json payload is exactly one strict JSON value: `JobPayload.FromBytes` and `CopyBytes` reject comments, trailing commas, a second value, and an empty body, the JSON serializer reads strict JSON, an HTTP or CLI signal like that answers 400 or a usage error, and an outbox row like that quarantines.
- HTTP: `POST /jobs` and `POST /jobs/{jobRef}/input` drop the `text` field; a payload's `json` field is the stored JSON text as a string, never a nested object, and a stored row within the inline size cap that is not strict JSON reads as `base64` with `malformed: true`.
- The operator views decode only json payloads into the `*_text` columns.
### Behaviour changes

- Automatic alerts are independent of the recording level: an enabled alert profile captures the failed, orphaned, terminal, and recovery transitions durably even at `EventRecording = Off`, retention never sweeps an alert-required event the projector has not consumed, and a poison event stays recoverable until replayed or dispositioned. One documented gap: a recurring job restarted after a terminal failure does not auto-resolve its incident at `Failures`/`Off` (see known-limitations).
- `Failures` recording now records every failed attempt, the orphaned attempt a reclaim writes, and the success that recovers from a failure — not only terminal failures.
- `failure_count` saturates at 32,767 instead of growing without bound; it still resets on success, and `MaxAttempts` registration caps at the same ceiling. Alert escalation's `occurrence_count` is unaffected.
- A schedule fire no longer bumps the schedule's `version` or `modified_at_utc`; only operator edits do.
- A retired definition's schedules are inert everywhere. Registration, a completion planned before the retire, and the schedule verbs (pause, resume, overrides, trigger) can no longer revive their cursors or wake the slot. Each schedule verb answers `NotFound`. Resuming or restarting a retired slot is no longer rejected: the worker claims it and lands it `Cancelled` without running the handler.
- Each namespace has one schedule lock. `RetireDefinition` and a worker's schedule registration take it exclusive; a completion that fires a recurring slot and the schedule verbs take it shared. A retire or registration therefore waits for the namespace's in-flight fires and verbs to commit, and they wait for it; fires never wait for each other.
- A worker start skips its schedule registration, and that lock, when the namespace holds the start's catalog hash and no stored cursor or slot would move. `namespaces.catalog_hash` now hashes the whole registered catalog and is written by that registration, not by the worker start.
- On SQL Server, `correlation_key` and the tag search column compare bytewise, as they already did on PostgreSQL and SQLite. A correlation filter no longer matches a key that differs only by case, and a tag filter no longer matches full-width letters, a different emoji, or a sharp-s spelling.
- A correlation filter is trimmed and checked like a key, and a tag value filter ignores surrounding whitespace, on every provider.
- A job ref resolves only while its job row exists. Once retention purges the job, by-ref reads return null and the by-ref HTTP routes answer 404; its events stay queryable in `events_view`, and by job id.
- Retiring a definition also stops the jobs running when it lands: the attempt finishes, then the job lands Cancelled with `JobDefinitionRetired` instead of retrying, rescheduling, or rolling a recurring slot over. Workers learn of a retire on their next heartbeat.
- Worker events carry a null actor and name their worker by `worker_id`. Retention keeps a worker row as long as events can name it: the longer of `WorkerRetention` and `JobEventsRetention`, counted from the newest event about the worker, recovery's included, and never while it still leases an Executing job.
- Automatic retention also deletes expired tenant events, which live in the `sys` namespace.
- An instance handler registered in DI is the instance invoked, so a typed `HttpClient` keeps its configuration; a Singleton registration is shared by every concurrent attempt. An unregistered handler is constructed per attempt and disposed when the attempt ends (`DisposeAsync` first), and a dispose that throws fails the attempt.
- A stale `expectedVersion` on definition overrides, retire, or schedule overrides answers `VersionConflict` (409 `versionConflict`) instead of `Rejected`, as every other versioned verb already did. `SetDefinitionOverridesResponse` and `RetireDefinitionResponse` carry the definition's `Version`.
- The alert, definition, outbox, and tag response interfaces extend `IControlResponse`; the versionless families report a null `Version` and keep their JSON shape.
- A failed attempt that retries within budget records execution status `failed` (200), not `rescheduled` (150), which now means only a handler-requested reschedule. A query that counted retries by 150 counts 200 with to-status `ready`.
- A signal body that is not UTF-8 or holds a NUL byte answers 400; an outbox row like that quarantines.
- The descriptions of `job.rescheduled`, the `Failures` audit level, the `OnFailure` alert profile, the `job` and `worker` actors, and the `failed` execution status now say what Acta records; behaviour is unchanged.
- A job stores at most one result, on its `jobs_state` row: a one-shot job's terminal success, or a recurring job's latest successful occurrence. Every claim and every restart clears it, so a running attempt or a failed occurrence leaves the job without one. The `results` table and its per-execution history are gone, and a successful completion writes one row instead of two.
- The dashboard's job view shows the input and the result beside the status; the Input and Result tabs are gone.
- On SQL Server, events are clustered by worker, then id, so each worker appends to its own end of the table instead of every worker contending for one last page; PostgreSQL keys events the same way. A purge deletes events by that pair.
- A generic input or output type is stored without assembly versions (``System.Collections.Generic.List`1[MyApp.Line]``), so an application version bump no longer reports contract drift for it.
- Startup and migration apply refuse a database whose migration history names a baseline this build does not ship, and the error names it. Applied over an earlier release candidate's database, the re-cut baseline changed nothing and left that cut's schema in place.
- Three metrics join the `Acta` meter: `acta.executions.fenced` counts attempts stopped because a write found their job held by another execution, `acta.lease.headroom` records how long an attempt had left on its lease when a renewal confirmed it, and `acta.alerts.lag` records how far the alert projector's cursor stood behind the database clock when a pass began.
- The SQLite floor is 3.51.0, up from the documented 3.42: batch completion uses `jsonb_each`, which SQLite added in 3.51.0, so an older engine started but could not complete a job. Startup now reads `sqlite_version()` and refuses an older engine with an error naming both versions; the engine `Microsoft.Data.Sqlite` bundles clears the floor.

### Fixes

- A handler write from an attempt that no longer holds its job changes nothing. Checkpoints of every kind, waits, timers, steps, notes, a state reset, and a child start each check the job is still executing that attempt on that worker, under a lock on its `jobs_state` row held to commit. Before, an attempt cancelled, restarted, or reclaimed under a running handler could overwrite the next execution's variables or mark its at-most-once step Interrupted until the next heartbeat stopped it. A refused attempt now stops as a lost lease does, with no completion and no retry charged, and a note from it is no longer recorded.
- On SQLite, a step whose retry instant came due while `start_step` ran is answered Suspend. Each of the script's statements read the clock afresh, so the attempt was invoked without being counted, and a budget of two attempts could run the body three times. On every provider a step's next attempt now clears the retry instant it spends.
- A bounded group wait that runs out of time resumes its parent in one pass, however many members it holds. Each member's latch is armed with the group's stored deadline itself, and a latch first armed past it times out at once. Before, each member first reached after the deadline armed a fresh one-second bound and suspended the parent again, so a group's overshoot grew with its size.
- Typed `RunAndWaitAsync` reads the result of the execution it saw succeed. After a restart whose second result was too large to store, it returned the first execution's result; now it throws.
- Typed `ExecuteChildAsync` reads the result of the child execution that released the parent, and throws when that execution stored none. It returned an older execution's result after a restart, and a value-type default such as 0 for a child that stored no result.
- On SQLite, the recovery pass's lane repair seeks the lanes primary key instead of scanning and sorting every lane inside the write transaction.
- The checkpoint and tag shape checks accept code values this build does not name, so a future checkpoint kind or status, or tag scope, needs no table change.
- A malformed name or key in a query string or route segment answers 400 instead of a sanitized 500. `GET /tenants/{tenantName}` answers 400 for a name that is not a tenant name, where it answered 404.
- A payload type whose state is get-only properties set through a constructor travels as JSON. It was classified as carrying no payload, so the handler received default values and a result of that shape was dropped.
- Two job names that differ only in `.` and `-`, such as `send.mail` and `send-mail`, compile and warn ACTA0106, as do names matching a member the manifest class declares or a type it uses; they failed the build with duplicate members.
- The dashboard's schedule editor saves with the version its draft was opened at, so another operator's change made while the editor was open is refused instead of silently reverted.
- An outbox row whose tags hold a null entry, or that fails reconstruction any other way, is quarantined alone; it stalled its whole claimed batch on every relay tick.
- A stale relay pass no longer deletes an outbox requeue or discard it never applied. A command parked after another pass consumed the previous one starts at the same version, and the stale pass's consume matched it by version; a pass now consumes only the command it read.
- An outbox requeue or discard replayed after a relay crash between its source change and its evidence records one event naming the rows it changed, and changes no other row. The relay now stores the rows a command targets in the command before it changes them, and records the evidence and consumes the command in one statement; a replay named no rows, a crash after the evidence recorded the command twice, and a stale pass of a command that targets every quarantined row swept rows quarantined since.
- On SQL Server, the outbox relay's finalizes and the operator requeue and discard seek the producer's table by key, so a producer transaction still open on the table no longer holds them up. On a small table they scanned it and waited for that transaction to end, and a long one failed the relay tick.
- A job of a retired definition that recovery returns to Ready is claimed and landed Cancelled, even by a worker that had stopped claiming the definition for want of its handler; it stayed Ready forever.
- On SQLite, a job due before 1970 is claimed; the claim never reached it, and the worker retried every poll floor.
- A Redis wake whose jitter draw was zero no longer disables remote wakes for its channel until the process restarts.
- A metric listener that throws no longer stops a worker's recovery passes for good.
- Application types in the root namespace named like the types generated code uses, such as `JobContext` or `ValueTask`, no longer break the build: the generated manifest names every type with `global::`.
- On SQL Server, rate-limited jobs no longer deadlock in `reserve_rate`. A call on a meter whose bucket was not yet stored took a range lock over the gap that holds the meter's reservations and the next meters, and a chaos run with three meters recorded 150 to 190 deadlocks, each retried after the deadlock monitor picked a victim. Calls on one meter now serialize on the meter's own lock.
- On SQL Server, a completion batch no longer deadlocks with a wait or a raise on the same job's slots. The batch probed an awaited slot under `HOLDLOCK`, locking the gap after it, and only later asked for a parent latch's lock that a waiting raise held. It now takes every slot lock in one name-ordered pass before it touches a slot row.
- A note written with `ctx.NoteAsync` records the worker whose attempt wrote it. It stored worker 0, so on SQL Server every worker's notes appended at one point of the events key.
- On SQL Server, a binary parameter bound without a size is declared `varbinary(max)`, so a statement keeps one cached plan instead of one per payload length.
- Under reflection-off Native AOT, `sys.alerts` writes and reads its poison-event records when the application's JSON resolver has no `string` metadata: Acta's own context now covers every value Acta persists, `string` and `long` included. The write failed, and since it lands before the cursor moves, the projector could not get past that event.
- A `[Job]` handler named with a C# keyword, declared as `@event` or named `await`, compiles: the generated invoker writes the name with its `@`, as it now does a keyword segment of the root namespace. It emitted `Handlers.event()` and failed the build.
- A graceful drain waits for the descendant cancel that a completion repeating apart starts when it lands. It read which cancels to wait for before those completions landed, so the stop that followed could cut a handler-cancelled job's walk short and leave its descendants running.
- A cancel walks the job's descendants to the end when its caller stops waiting. The dashboard's cancel walked on the request's token, so a closed tab or a proxy timeout on a large tree left children running.
- When a handler cancels its job, a descendant walk that fails partway runs again from the root until it finishes or the worker stops. A database error ended the walk and left the rest running.
- A recurring job whose default input encodes to zero bytes, such as a handler that takes `ReadOnlyMemory<byte>`, registers at worker start. Its slot was written with NULL bytes beside a payload format, which the input pair check refuses, so the start failed; on SQLite a batch enqueue of an empty text or byte payload failed the same way.

### Evidence

The engine was certified on `599e28e8` with the Acta Bench full profile on SQLite, PostgreSQL, and SQL Server, in seven bundles reported in [`docs/benchmark.md`](./reference/benchmark.md). The bench changes between the bundles touch only `tools/Acta.Bench` and its tests; `src/` is the same in all seven.
- **Result.** No case failed safety or liveness in any bundle, and every trial's ledger passed the certification checks.
- **Chaos certification.** F09 passed at 1,000,000 jobs on PostgreSQL and on SQL Server: 24 workers of 64 executors, a worker killed every 5 s for 7 minutes, 84 and 83 kills, every one of a busy worker whose work was reclaimed, and 16 ledger checks with no violation. SQLite passed at 10,000 jobs on 3 workers.
- **Bench defects found during the run**, each fixed in the bench alone:
  - The memory guard counted the database container's page cache as used memory and stopped PostgreSQL in the 64 KB payload trials. It now counts only memory the kernel cannot reclaim (`fb8f8414`).
  - The owned PostgreSQL server allowed 500 connections, too few for the full chaos fleet. The refused attempts exhausted the host's TCP ports, so a replacement worker could not start. It now allows 2,500 (`fb8f8414`, `988764e6`).
  - A replacement worker whose SQL Server login timed out on the saturated host ended F09. The bench now starts a replacement again, up to three times, as a process supervisor would, and records every failed start; neither rerun needed one (`988764e6`).
  - 10,000 chaos jobs drained before enough kills hit busy workers on the servers. The reruns seeded 1,000,000, the scale useacta.net states.
  - The full profile validated only at 0.8 of a case's discovered rate, which discovery's 15 s trials can overstate, so a case that missed it had no validated rate at all. A case where no rate holds at 0.8 is now measured at 0.7, 0.6, and 0.5 in turn (`05e5c27c`).
  - On Linux, a bench worker read its controller's start time a few milliseconds off and stopped before it was ready; the tag's NativeAOT check found it. The evidence ran on Windows, where the two reads agree, and the release carries the fix (`5511252d`).
- **Reruns.** PostgreSQL `--full` on `fb8f8414`, then F09 alone on SQL Server and on PostgreSQL on `988764e6`, both passing. Then every capacity row still unvalidated, on `05e5c27c`: P01 on SQLite; M02, M04, O02, O03, and P01 on SQL Server; L01, C01, P01, I05, M03, M04, O03, E01, and E03 on PostgreSQL. The other SQLite and SQL Server cases come from `599e28e8`.
- **Capacity.** A row is validated only when an arrival rate passes every independent validation trial. One PostgreSQL worker of 64 executors validated at 7,680 no-op jobs per second end to end; at 8,960, one of five trials was limited by the bench's own load generator, and at 10,240 the backlog grew. Still INCONCLUSIVE, with correctness passed: O03, one hot concurrency key, on PostgreSQL and SQL Server; I05 on PostgreSQL, which sustained about 310 roots/s, below its lowest frozen rate of 400; and PostgreSQL's E01 soak, where the load generator fell behind. SQL Server's E03 offered 3,200 roots/s without growing the backlog, so it established no overload.
- **useacta.net.** The homepage states 7,680 fully executed, durably completed jobs per second from L01 and a 77,662 roots/s steady drain at 8 workers from L04. The batch-enqueue and pickup-latency figures from rc.5's round are gone, since this bench has no comparable row. The million-job line points at this evidence.

## 1.0.0-rc.5

Tagged 2026-10-17. Upgrading from rc.4 takes the changes below.

### What a consumer must change

**Drop and reprovision every database**, including one an earlier rc.5 build provisioned: the migrations table changed shape and nothing translates it.

Packages and namespaces:

- `Acta.Relational` and `Acta.Runtime` are gone; their code ships in `Acta`, which every provider brings. Drop the references; `using Acta.Runtime;` becomes `using Acta;`, a log filter on `Acta.Runtime.X` becomes `Acta.X`, and the system-job manifest `RuntimeJobs` is `ActaJobs`.
- Each package has one namespace, its own name: replace sub-namespace usings (`Acta.Postgres.Configuration`, `Acta.AspNetCore.Configuration`, `Acta.Testing.Hosting`, ...) with the package root.

Configuration:

- `UsePostgres`, `UseSqlServer`, and `UseSqlite` take `Action<SqlProviderOptions>`; the per-provider options types are gone. On SQLite the schema is always `main`.
- An outbox source is chosen by connection string: `source.UsePostgres(connectionString)` and its siblings; the `XOutboxSourceOptions` types are gone.
- `JobsOptions.ExecutionProfile`, the `ExecutionProfile` enum, and `JobsOptions.ClaimBatchSize` are gone. A worker claims for every free executor; lower `MaxConcurrentExecutors` to claim less.
- `DriverVersionPolicy` is gone: a driver of another major version logs one warning and runs.

Jobs and statuses:

- `JobStatusCode.Dispatched` (40) is gone; a claim moves a job straight to `Executing`.
- `sys.recovery` is gone: crash recovery runs on the workers' heartbeat. `RegisterSystemJobs` still turns it off.
- A claim writes no `job.execution-started` event: `EventCode.JobExecutionStarted` (40), `ExecutionStatusCode.Executing` (50), and `ExecutionBehavior.Live` are gone. An attempt is recorded once, by `job.execution-finished`.
- `EnqueueBatchAsync` takes at most 1,000 rows (was 5,000).
- Tags attach only to tenants, namespaces, definitions, and jobs: `TagTarget.ForSchedule`, `ForWorker`, `ForAlert`, `ForEvent`, their `/tags` routes, and the `Tags` filter on the schedule, worker, alert, and event lists are gone.
- Durable settings (`ISettings`, the `settings` table, event 160) are gone.
- The `Acta.Testing` scenario API (`Scenario.For`, `ScenarioSession`) is gone: drive jobs through `IActaTestHost`.
- The gauge `acta.executing` is `acta.jobs.inflight`, filtered to `state = executing`.
- An uncaught `StepExhaustedException` fails the job at once with `job.non-retryable-exception` instead of spending its retry budget, since every retry would replay the exhausted step; on a recurring job it rolls over to the next occurrence.
- `NotSupportedException` and `NotImplementedException` roll a recurring job over to its next occurrence, alerting like any failure, instead of ending its schedule.
- `ctx.FailAsync`, `CancelAsync`, `RescheduleAsync`, and the waits called inside a step body decide the job, as they do from the handler body, instead of failing the step.
- An interval schedule fires at most once a second: a shorter interval is `ACTA0122` at compile time, and the override verb refuses one.

Identifiers:

- A name (namespace, job, schedule, signal, tag, lane, tenant, rate meter) is ASCII `dotted.kebab-case`, lowercased on input. A key (deduplication, concurrency, correlation, lock) is printable ASCII kept exactly as given, so `Order-1` and `order-1` are two keys. Display text is any Unicode.
- Two inputs tighten: a correlation key must be printable ASCII, and a tenant or lane must be a valid name.
- `IdentifierSyntax` and `AdminTextLimits` are replaced by `NameSyntax`, `KeySyntax`, and `TextLimits`.
- Renamed to match: `TenantKey` is `TenantName` (and `tenant_key` is `tenant_name`, in the outbox table too); `[Job(RateName = ...)]`; `alerts.deduplication_key`; `events.actor` and the `actor` argument of control verbs. On SQL Server an outbox table's `deduplication_key` and `concurrency_key` take the collation `Latin1_General_100_BIN2_UTF8`.

Responses and read models:

- Every list returns its own `ListXResponse` of `ListXItem`, every get its own `GetXResponse`, and every control verb its own `<Verb><Noun>Response`, replacing `PagedResult<T>`, the `*Detail` types, and the shared `*ControlResult` types. Members and JSON are unchanged; the OpenAPI schemas take the new names.
- `AdminControlAction` is gone: tenant and namespace verbs answer `ControlAction`, which gains `AlreadyInState = 6`; `VersionConflict` is 5 for every verb.
- HTTP control responses drop `message` (build text from `action` and `status`), and job controls no longer echo `jobRef`.
- `GetCheckpointsAsync`, `GetJobIdAsync`, `GetStatusAsync`, `GetInputAsync`, and `GetResultAsync` wrap their value in a response (`.Items`, `.JobId`, `.Status`, `.Input`, `.Result`); a lookup that matches nothing answers `null`.
- The enqueue contract is `EnqueueJobRequest`, `EnqueueJobResponse`, and `EnqueueJobAction`; `EnqueueBatchAsync` returns `EnqueueJobsResponse`.
- Wait results are `ChildWaitOutcome`, `ChildrenWaitOutcome`, and `SignalWaitOutcome`; `AlertDeliveryOutcome` is `AlertSendStatus`; `ActaControlDecision` is `ActaControlVerdict`; `ActaControlRequest` is `ActaControlContext`.
- Code families drop the `Job` prefix (`CheckpointKindCode`, `StepStatusCode`, `EventReasonCode`, ...), and `JobAuditLevelCode` is `DefinitionAuditLevelCode`. A stored id a newer Acta wrote decodes as the family's id-0 member instead of throwing.
- `GetOverviewQuery.IncludeSlowCounts` and the overview's `JobCount` and `SystemJobCount` are gone.
- A tag read answers `{"items": [...]}`; the input template carries its skeleton as JSON text in `templateJson` and answers 404 for an unknown job.
- A worker's last heartbeat is `LastSeenAtUtc` (`lastSeenAtUtc` in JSON) on `GetWorkerResponse` and `ListWorkersItem`, and `WorkerLastSeenAtUtc` on `GetJobExplanationLease`, the name the `workers` column has.

Schema and direct SQL:

- Migrations are `M{yyyyMMddHHmmss}_{name}.sql`, and the `migrations` table is `name` and `applied_at_utc`. Routines and views ship inside migrations; the startup installer is gone.
- `steps` and `schedules` are keyed by `(job_id, name)`: `steps_view` and `schedules_view` have no surrogate id, and a `ListSchedules` cursor from an earlier build is rejected.
- Code columns carry no value-list CHECKs, so a new code value needs no migration.
- `steps_view` and `checkpoints_view` name their decoded status `status`, as every other view does (was `state`), and `alerts_view` adds `acknowledged_at_utc`.
- Only the hot paths stay routines: enqueue, claim, complete, steps, checkpoints, signals and sleep timers, meters, the heartbeat, recovery, and retention. On SQL Server the routines and table types are named verb first (`enqueue_job`, `enqueue_jobs`, `claim_jobs`, `acta.enqueue_tags_batch`, ...).
- The SQLite outbox DDL uses `INTEGER PRIMARY KEY AUTOINCREMENT` and `STRICT`; a table from the earlier script keeps working.

### Execution engine

A worker is one claimer, its executors, and one finalizer, and the database renews only what the process holds. Nothing a consumer calls changes.

- A claim moves its rows straight to Executing: one execution path, no profiles.
- The finalizer lands up to 128 completions of any shape in one `complete_executions` call and repeats a write until it lands. A failing database stops intake instead of growing memory.
- The heartbeat renews only the executions and locks the process holds; anything else lapses to crash recovery.
- Crash recovery runs on the heartbeat: a dead worker's jobs are back within two leases, six minutes at the default heartbeat.
- An attempt cancels at its own lease deadline when renewals stop, so a database outage stops the handler.
- A definition override reaches every worker within one heartbeat.
- A claim starts where the worker's last full claim ended, so it skips the dead index entries earlier claims left behind.
- SQLite syncs every commit (`synchronous = FULL`), so the `AtMostOnce()` caveat for SQLite is gone. Single enqueues and workers with few executors pay for it in throughput, and on Windows one job at a time picks up in about 20 ms instead of 2 ([known limitations](./known-limitations.md)).
- The system slots claim at Realtime, so a Realtime backlog no longer starves them.
- Retention walks `runtimes` from a cursor instead of an index, and SQL Server no longer page-compresses `results`.

### Additions

- `JobRef`, `AlertRef`, and `WorkerRef` also parse the plain Guid behind the ref, hyphenated or not, with or without the prefix.

### Fixes

- SQL Server enqueue seeks its deduplication index instead of scanning `jobs` under `UPDLOCK`, which could escalate to a table lock.
- SQL Server enqueues of different deduplication keys no longer wait for each other: each locks its own key with `sp_getapplock`. A refused key lock raises error 51205, retried like a deadlock.
- SQL Server steps and checkpoints of different jobs no longer queue behind one range lock.
- SQL Server never escalates locks on `jobs` (`LOCK_ESCALATION = DISABLE`).
- A job's rows (`runtimes`, `results`, `steps`, `checkpoints`, `schedules`) carry no foreign key to `jobs`; `PurgeJob` and retention delete them with the job.
- The SQL Server claim no longer deadlocks with an operator verb.
- Raising or resolving an alert no longer deadlocks against a purge of its job on PostgreSQL.
- A SQL Server rate meter no longer refuses the last job of a burst.
- The overview's counts and the Failed list read indexes instead of scanning `runtimes`, and recovery reads only in-flight rows on PostgreSQL and SQLite.
- The dashboard's lists seek by namespace on PostgreSQL and SQLite, so a page costs the same at any history size.
- The overview no longer blames idle workers in one namespace for another namespace's backlog.
- `sys.alerts` skips first-attempt successes, so a failure's alert no longer waits behind them.
- The outbox relay drains a backlog in one tick, and a SQLite outbox source deletes relayed rows without scanning its backlog.
- A scoped service that throws while the attempt's scope is disposed no longer leaves the job Executing with its executor held.
- A handler cancel walks the job's descendants even when the first completion write committed and lost its answer.
- A metrics listener that throws no longer strands claimed rows until their lease lapses.
- On PostgreSQL two first starts of one step no longer fail the later one with a unique violation.
- Recovery's stale child-latch read seeks `ix_checkpoints_pending_latches` instead of scanning `checkpoints`.
- A SQLite completion stamps every row it writes with one instant.

### Documentation

- The guides are [`docs/developer-guide.md`](./developer-guide.md) for writing jobs and [`docs/operator-guide.md`](./operator-guide.md) for running them; contributor pages moved into `CONTRIBUTING.md`.
- The latest benchmark round is [`docs/benchmark.md`](./reference/benchmark.md); the release notes record each certification verdict.

### Evidence

Certified on `ba12ef95`; the tagged commit adds test fixes and leaves `src/` unchanged. The three standard gates (10,000 jobs, 5 steps of 1 s, 7 minutes of chaos; PostgreSQL and SQL Server on 8 workers of 8 executors, SQLite on 6 of 8) and the PostgreSQL ensemble (three processes over two namespaces, 4,000 jobs) passed, with kills in flight in every work shape. Both million-job runs, on PostgreSQL and SQL Server (1,005,000 jobs each, 24 workers of 64 executors, 5 steps of 250 ms, 12 minutes of chaos), passed the same way. The benchmark round on the same commit is [`docs/reference/benchmark.md` at the tag](https://github.com/acta-dotnet/acta/blob/v1.0.0-rc.5/docs/reference/benchmark.md). Against rc.4's best profile on the same machine, drain more than doubles on PostgreSQL and SQL Server and grows fivefold on SQLite, and pickup latency and enqueue are level or ahead on the servers. Three cells trail: SQLite picks up one job at a time in about 20 ms on Windows ([known limitations](./known-limitations.md)), its single enqueues run at about 1,400 a second now that every commit syncs, and one deep lane runs about a quarter below rc.4's Direct profile, since each handoff waits for the previous completion to commit.

## Earlier releases

The notes for 1.0.0-rc.4 and every release before it are in [the file at that tag](https://github.com/acta-dotnet/acta/blob/v1.0.0-rc.4/docs/release-notes.md).
