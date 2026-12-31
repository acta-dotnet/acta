# Job-authoring diagnostics

The `[Job]` source generator reports every problem it finds in a handler, a schedule, or a payload-format declaration as a compiler diagnostic with an `ACTA01xx` id, and the analyzers in the same package report a catch or delegate wrapper that can take Acta's control flow, a recorded name that can never be valid, a discarded wait or child outcome, a wait raced with `Task.WhenAny`, a stored value declared as `object`, as a tuple or as a job handle, and a `using` on a resource borrowed from a step.
Each section below is one id: what the generator found, what to change, and the smallest example that clears it.
The message you see in the build output names the exact member and variant; the id is the same for every variant of a section.
A generator error can exclude a job from its manifest.
An analyzer error fails compilation independently of manifest generation.

The families `ACTA02xx` (code families), `ACTA04xx` (schema model), and `ACTA05xx` (projections) belong to Acta's own build and never fire in an application.

## ACTA0101 <a id="acta0101"></a>

**Duplicate `[Job]` name within the manifest.**
Two handlers in one namespace declare the same job name.
The name is the durable contract the engine, the dashboard, and SQL address, so it is unique per manifest.

Rename one of them.
The names are dotted kebab-case, so `send-invoice` and `send-invoice.v2` are two jobs.

```csharp
[Job("send-invoice")]        public static Task Send(SendInvoice input) => ...;
[Job("send-invoice.v2")]     public static Task SendV2(SendInvoiceV2 input) => ...;   // was a second "send-invoice"
```

## ACTA0102 <a id="acta0102"></a>

**Invalid `[Job]` name.**
A name is dotted kebab-case: segments of `[a-z][a-z0-9-]*` joined by `.`, no trailing dash, at most 128 characters, and `sys` or a `sys.` prefix is reserved for the system jobs.

Lowercase it, join words with dashes, and keep version suffixes as `.v2` or `-v2`.

```csharp
[Job("ship-order")]          // not "ShipOrder", "ship_order", or "sys.ship"
```

## ACTA0103 <a id="acta0103"></a>

**Invalid handler signature.**
The message names the variant.
The canonical shape is `Handle(TIn, JobContext, CancellationToken)`, where the input comes first, `JobContext` and `CancellationToken` are optional and in that order, and an async handler returns `Task`, `Task<TResult>`, `ValueTask`, or `ValueTask<TResult>`.

The variants and their fixes:

- Parameters out of order, or a parameter after `JobContext` or `CancellationToken`: input first, then the two optional ones.
  Dependencies come through the constructor, not the method.
- A second `JobContext` or `CancellationToken`: a handler takes at most one of each.
- A `ref`, `out`, `in`, or `ref readonly` parameter: the generated manifest passes every argument by value, so drop the modifier.
- `async void`: return `Task` or `ValueTask`, so the engine can await the attempt.
- A nested awaitable such as `Task<Task<T>>`: return the inner shape, `Task<T>`.
- An interface parameter among several inputs: the generated argument record serializes every parameter as input, and an interface reads as a dependency.
  Inject it through the constructor.
- A framework type as the input (`JobContext`, `CancellationToken`, a task): the first parameter is `TIn`; a payload-less job takes a parameterless record such as `record Reconcile;`.
- A generic method, or a method in a generic type: every handler resolves to one closed handler type, `TIn`, and optional `TResult`.
- A `private`, `protected`, or `private protected` method or containing type: the generated manifest calls the handler from a class of its own, so both are `public`, `internal`, or `protected internal`.
- An instance method of a struct: a handler instance comes from DI or is built for the attempt, so make the method `static` or the type a class.
- `JobContext` on a synchronous handler: the calls on the context are asynchronous, so a handler that takes it returns an awaitable.

```csharp
public sealed class InvoiceHandlers(InvoiceService invoices)
{
    [Job("send-invoice")]
    public Task Handle(SendInvoice input, JobContext ctx, CancellationToken ct) => invoices.SendAsync(input, ct);
}
```

## ACTA0104 <a id="acta0104"></a>

**Duplicate input type (warning).**
Two handlers in one namespace take the same input type, so the typed enqueue `jobs.EnqueueAsync(new SendInvoice(...))` cannot pick one.
The manifest is still generated.

Give each job its own input record, or enqueue those jobs through the generated call, which names the job: `jobs.EnqueueAsync(ShippingJobs.SendInvoice(new SendInvoice(...)))`.

## ACTA0105 <a id="acta0105"></a>

**Invalid `[Job]` or `[Schedule]` policy value.**
A duration argument such as `ExecutionTimeout`, `Deadline`, `Retention`, or a schedule's `ExpireAfter` is not a non-negative Acta duration, or `Backoff` is not a backoff, or a numeric knob such as `MaxAttempts` or `ConcurrencyLimit` is out of bounds, or an `ExecutionTimeout` is outside one second to 2,147,483 seconds, or a code argument is undefined.
It is a build error, and the job's manifest is not generated until it is corrected.

Durations are a number and a lowercase unit (`30s`, `5m`, `2h`, `1d`) or ISO 8601 (`PT5M`).
A backoff is one delay (`"30s"`) or a curve of first delay, longest delay, factor and jitter (`"1m..8h x2 ~10%"`).
`Retention` alone also takes `"never"`, in lowercase.

```csharp
[Job("sync-crm", MaxAttempts = 5, Backoff = "30s..10m x2")]
```

## ACTA0106 <a id="acta0106"></a>

**Generated member name collision (warning).**
Each job becomes a member of the manifest, named by removing the separators from its name and ignoring case, so `send-mail` and `sendmail` collide, and so does a job named `descriptors`.
The colliding members are left out of the manifest; the jobs are still deployed and run.

Rename the job so the derived member is unique.

## ACTA0108 <a id="acta0108"></a>

**A schedule faster than once a minute (warning).**
Every firing writes events, which are kept for `JobsOptions.Retention`, 90 days by default, so a job on a five-second schedule keeps millions of event rows.
The warning names the job's fastest such schedule: an interval under a minute, with how many times a year it fires, or a cron that can fire more than once a minute: `@every_second`, or one whose seconds field is more than one plain number.
The job is still in the manifest.

State what Acta keeps on the `[Job]`: a permanent job states `EventRecording`, and a per-occurrence job, which makes a new job per firing, states `EventRecording` and `Retention`.
Any value clears the warning: `EventRecording.Failures` keeps failed attempts and control actions, and `EventRecording.Audit`, the default, keeps every event.

```csharp
[Job("sync-orders", EventRecording = EventRecording.Failures, Retention = "1d")]
[Schedule("every-5s", "PT5S")]
public Task Sync(JobContext ctx, CancellationToken ct) => ...;
```

## ACTA0121 <a id="acta0121"></a>

**Invalid `[Schedule]` declaration.**
The variants: a `[Schedule]` on a method without `[Job]`; a schedule name that breaks the data-name rule (`[a-z0-9][a-z0-9_-]*` segments joined by `.`, without leading or trailing `-` or `_`, max 128 chars) or uses the reserved `sys`/`sys.` name; the same schedule name twice on one job; a blank expression; a `Lane` on a scheduled job; a blank `Environments` entry.

```csharp
[Job("nightly-close")]
[Schedule("nightly", "0 2 * * *", TimeZoneId = "Europe/Ljubljana")]
public Task Close(NightlyClose input, CancellationToken ct) => ...;
```

## ACTA0122 <a id="acta0122"></a>

**Invalid schedule expression.**
The expression is neither a cron expression in the Cronos dialect (5 or 6 fields) nor an interval of whole milliseconds and at least one second, since an occurrence is stored at millisecond precision.
An interval's largest unit is the day: `"P1M"` and `"P1Y"` are refused, because a month and a year have no fixed length.
Examples: `"0 * * * *"` (hourly) or `"*/15 * * * * *"` (every 15 seconds) for a cron; `"5m"`, `"PT5M"`, or `"P1D"` for an interval.

## ACTA0123 <a id="acta0123"></a>

**A scheduled handler's input cannot be constructed.**
A scheduled job, permanent or per-occurrence, seeds its input from `new TIn()` when the definition deploys, the same for every occurrence, so a `[Schedule]` handler's input needs an accessible parameterless constructor, and a handler taking several input parameters cannot carry a schedule, since its generated argument record has none.

Use a parameterless record for the input: `public sealed record NightlyClose;`.

## ACTA0124 <a id="acta0124"></a>

**Invalid `[Schedule]` policy value.**
`MaxOutstanding` below 1, an undefined `FullBehavior` or `MisfireStrategy`, or a `TimeZoneId` that is neither `"UTC"` nor a valid IANA zone id (such as `"Europe/Ljubljana"`; Windows ids and `"localtime"` are refused).
The strategies are `Skip`, `CatchUpOnce`, `CatchUpLatest`, and `CatchUpAll`; the behaviors `Wait` and `Skip`.

## ACTA0125 <a id="acta0125"></a>

**`MaxOutstanding` on a permanent definition.**
A definition declared with `ScheduledDelivery = ScheduledDelivery.Permanent` fires through one permanent job that holds one occurrence at a time, so its schedules allow only 1.
Drop the argument, or use the default `PerOccurrence` delivery under a new job name, since delivery is immutable once deployed.

## ACTA0126 <a id="acta0126"></a>

**Incomplete `[Schedule]` expiration.**
`ExpireAfter` and `ExpireAction` go together: an age of at least one second, and `Continue` or `Pause`.

```csharp
[Schedule("hourly", "0 * * * *", ExpireAfter = "1h", ExpireAction = ScheduleExpireAction.Continue)]
```

## ACTA0127 <a id="acta0127"></a>

**Incomplete `[Schedule]` source.**
A schedule's occurrences come from one source: a cron or interval expression, or a calendar named by `Calendar`, never both and never neither.
A `Calendar` or `Availability` name is dotted kebab-case.
The build does not check that the catalog publishes the name; a deploy does.

```csharp
[Schedule("business-day", Calendar = "settlement-days")]                       // calendar as the source
[Schedule("quarter-hourly", "*/15 * * * *", Availability = "office-hours")]    // expression, filtered by availability
```

## ACTA0129 <a id="acta0129"></a>

**Incomplete `[Schedule]` bounds.**
`StartAtUtc` and `EndBeforeUtc` are UTC instants written with a `Z`, `yyyy-MM-ddTHH:mm:ssZ`.
The schedule's occurrences fall in [start, end), so when both are given the start is earlier than the end.

```csharp
[Schedule("year-end-push", "0 * * * *", StartAtUtc = "2027-12-01T00:00:00Z", EndBeforeUtc = "2028-01-01T00:00:00Z")]
```

## ACTA0131 <a id="acta0131"></a>

**Invalid `[JobPayloadFormatDeclaration]`.**
A custom format uses an id in 128..255 (0..127 are Acta's), a dotted kebab-case name of at most 64 characters that is not `json`, `bytes`, or `none`, an id and a name unique in the compilation, and it decorates the class that implements `IJobPayloadSerializer` for the format.

## ACTA0132 <a id="acta0132"></a>

**Invalid `[Job]` payload-format usage.**
`Format` sets input and result together, so it is not combined with `InputFormat` or `ResultFormat`; `ResultFormat` has no meaning on a handler that returns nothing; a handler taking several input parameters travels as one generated record, which only JSON or a custom format can carry; and a format name must be a built-in or a declaration in the compilation.

## ACTA0142 <a id="acta0142"></a>

**Invalid duration unit.**
Acta durations use lowercase `ms`, `s`, `m`, `h`, and `d`; there are no calendar units, so a month or a year is written as days, and `1M` is not a minute.

## ACTA0151 <a id="acta0151"></a>

**A catch can take Acta's control flow.**
A wait, a sleep, `RescheduleAsync` and `PauseAsync` end the attempt by throwing a `JobControlException`, which the worker turns into the job's next state.
A catch around such a call, a helper handed the context, or a pipeline behavior's `next()`, that catches it (`catch`, `catch (Exception)`, `catch (ActaException)`, `catch (JobControlException)`) and whose filter can let it in, runs code the call should have held back; if the handler then returns, the attempt fails.
A catch that throws another exception around it (`throw new PlatformException("...", ex)`) fails the job at once as well, with no retry, and the failure names the wrapper and the call.
Let it through, or filter on `ctx.EndsJob(ex)` to compensate only when a failure ends the job:

```csharp
catch (Exception ex) when (ex is not JobControlException)
catch (Exception ex) when (ctx.EndsJob(ex))
```

A catch that only observes, with no `await` in it and a rethrow at its end, is not reported, and neither is one for `ctx.FailAsync` or `CancelAsync`, which end the job.
Awaited work that must run however the attempt ends, such as a pipeline behavior writing its own outcome row, goes in a `finally`, which lets the control flow through and also runs when a wait suspends the job:

```csharp
try { await next(); }
finally { await outcomes.CloseAsync(runId); }
```

The same `JobControlException` control flow breaks when a wait, sleep, `RescheduleAsync`, or `PauseAsync` runs inside a delegate passed to an external wrapper such as `Task.Run` or a retry library (`pollyPipeline.ExecuteAsync`): the wrapper treats the suspension as an exception or detaches it from the handler.
Call those methods directly in the handler (or inside `ctx.RunWithLockAsync` / `ctx.RunStepAsync`) rather than inside an external delegate.

## ACTA0152 <a id="acta0152"></a>

**A name a handler records can never be valid.**
A step, variable, signal, timer, child or group name uses data-name syntax: `[a-z0-9][a-z0-9_-]*` segments joined by `.` without trailing `-` or `_`, at most 128 characters, and not `sys` or under `sys.`.
A name that breaks the rule fails its job at once, on the first attempt, so the build refuses one it can already see is broken: a constant or an interpolation whose own text contains forbidden characters (such as `/` or `@`), starts or ends a segment with `-` or `_`, has an empty segment, or uses `sys.` / `sys`.
A name built wholly at run time is checked only when the job runs.

```csharp
await ctx.RunStepAsync($"apply.{orderId}", ...);     // digit-leading segments and '_' are valid
await ctx.SetVariableAsync($"item.{n}", value);      // avoid '/' or '@', or leading/trailing '-' or '_'
```

## ACTA0153 <a id="acta0153"></a>

**Invalid job namespace.**
The name a `[JobNamespace(...)]` gives, on the assembly or on a class, is the namespace its jobs run in, and the generated manifest is named for it.
It is dotted kebab-case: segments of `[a-z][a-z0-9-]*` joined by `.`, no trailing dash, at most 64 characters, and `sys` or a `sys.` prefix is reserved for the system namespace.
No manifest is generated until it is corrected.

```csharp
[assembly: JobNamespace("payments")]       // not "payments_v2", "sys.payments", or "9-payments"
[JobNamespace("cards")]                    // the same rule on a class
```

## ACTA0154 <a id="acta0154"></a>

**A project with jobs declares no namespace.**
The name `[assembly: JobNamespace(...)]` gives is the namespace every job of the project is stored under, and the generated manifest is named for it, so a project with a `[Job]`, no such line and no `[JobNamespace(...)]` on a class gets no manifest.
The error is reported once, at the project's first `[Job]`.
Add the line once in the project, with the name its jobs are stored under: a project that ran its worker with `Run<T>("payments")` declares `"payments"`, because its stored jobs are under that name.
The name also names the generated class the worker takes: `"payments"` gives `PaymentsJobs`, for `j.AddWorker<PaymentsJobs>()`.

```csharp
[assembly: JobNamespace("payments")]       // the name the project's jobs are stored under
```

## ACTA0155 <a id="acta0155"></a>

**A job's class declares no namespace, and the project has no default.**
Some classes of the project declare `[JobNamespace(...)]`, and this job's class does not, nor does a class it is nested in, nor the assembly, so the job has no namespace to run in.
A base class's declaration does not count, since a derived class does not inherit it.
No manifest is generated.
The error is reported once per such class, at its first `[Job]`.

Add `[JobNamespace(...)]` to the class, or `[assembly: JobNamespace(...)]` with the namespace of every class that declares none.

```csharp
[JobNamespace("payouts")]                  // the namespace this class's jobs are stored under
public sealed class PayoutJobs(Bank bank)
{
    [Job("send-payout")]
    public Task Send(SendPayout input, CancellationToken ct) => bank.PayAsync(input, ct);
}
```

## ACTA0156 <a id="acta0156"></a>

**Two namespaces give their manifests one name.**
Each namespace of a project gets a manifest named for it, the name in Pascal case plus `Jobs`, so `a.b` and `a-b` both make `ABJobs`; names that differ only in case, as `ab` and `a.b` make, collide too.
The error is reported at each namespace's declaration, and no manifest is generated.

Rename all but one of the namespaces, so that each has a manifest of its own.

```csharp
[JobNamespace("orders.eu")]                // OrdersEuJobs
[JobNamespace("orders.eu-archive")]        // not "orders-eu", which also makes OrdersEuJobs
```

## ACTA0159 <a id="acta0159"></a>

**A type of the project has a generated manifest's name.**
The manifest of a namespace is a class in the project's root namespace, named for the namespace: `"shipping"` gives `ShippingJobs`.
A class, record, struct, interface or enum the project declares there under that name is a second definition of it, which the compiler alone reports as `CS0101` in the generated file.
The error is reported at the project's own type, and no manifest is generated.

Rename the type.
A class of handlers named for what it holds does not meet the manifest:

```csharp
[assembly: JobNamespace("shipping")]       // generates ShippingJobs

public static class ShippingHandlers       // not ShippingJobs
{
    [Job("ship-order")]
    public static Task Ship(ShipOrder order, JobContext ctx, CancellationToken ct) => Task.CompletedTask;
}
```

## ACTA0157 <a id="acta0157"></a>

**A wait, child, or map outcome is discarded.**
Bounded signal waits (`SignalWaitOutcome`, `SignalWaitOutcome<T>`), job/child waits (`JobOutcome`, `JobOutcome<TResult>`), group waits (`ChildrenWaitOutcome`), and maps (`MapOutcome<TKey>`, `MapOutcome<TKey, TResult>`) return their outcome instead of throwing when a wait expires or a child fails or cancels.
Leaving the result unread lets execution continue past a failed child or timed-out signal without handling it.

Inspect the returned outcome, call its escalation helper (`.ThrowIfTimedOut()`, `.ThrowIfFailed()`, `.ThrowIfAnyFailed()`, or `.ValueOrThrow()`), or assign to `_` to discard it explicitly:

```csharp
(await ctx.WaitSignalAsync("approved", TimeSpan.FromDays(7))).ThrowIfTimedOut();

var joined = await ctx.WaitChildrenAsync([email, sms]);
joined.ThrowIfAnyFailed();

_ = await ctx.WaitSignalAsync("optional", TimeSpan.FromMinutes(1));
```

## ACTA0158 <a id="acta0158"></a>

**A step, a sleep or a signal wait in a loop has the same name on every pass.**
A name names one step, one timer or one signal of the job.
What is reported: a `RunStepAsync`, `SleepAsync`, `SleepUntilAsync` or `WaitSignalAsync` inside a `for`, `foreach`, `while` or `do` loop, or inside a lambda handed to LINQ, `Parallel`, `List<T>.ForEach` or `Array.ForEach`, whose name is a constant or an interpolation with no hole.

- A step runs one body for all passes.
  Passes that run in turn replay the first pass's result without running their body.
  Passes that run together find the name still running: the second call throws `StepFailedException` before its body, and the job fails.
- A sleep holds the first pass only: its timer is over then, and every later pass returns at once, so a loop meant to look once a minute runs without a pause.
- A signal wait gives every later pass the first pass's answer at once: a signal keeps its first value, and a wait that expired stays expired.

Put what tells the passes apart into the name.
A name built wholly at run time is not checked.

A call after which its loop never comes round again is not reported: every path on from it returns, throws, breaks out of the loop, or ends the attempt with a control call of the context, such as `ctx.FailAsync` or `ctx.RescheduleAsync`, as in a loop of waits that ends on the answer it was waiting for.
A path that reaches the end of the loop's body, or a `continue`, is another pass, and so is a `break` that leaves only an inner loop or a `switch`.
The paths are followed one way at a time: where some break and others run on from the same statements, the call is reported.

```csharp
for (var round = 1; round <= 3; round++)
{
    var result = await ctx.WaitSignalAsync<LabResult>($"result-{round}", TimeSpan.FromHours(4));
    if (result.TimedOut)
    {
        await ctx.RunStepAsync($"ask-again-{round}", () => lab.AskAgainAsync(order, round, ct));
        continue;
    }

    // Not reported: the loop ends after this step on every path, so it runs once.
    await ctx.RunStepAsync("file-report", () => clinic.FileReportAsync(order, result.ValueOrThrow(), ct));
    return;
}
```

```csharp
for (var pass = 1; !await ctx.RunStepAsync($"check-{pass}", () => carrier.HasArrivedAsync(order, ct)); pass++)
{
    // Named "wait" on every pass this is reported: the first pass sleeps an hour, and every later one checks again at once.
    await ctx.SleepAsync($"wait-{pass}", TimeSpan.FromHours(1));
}
```

```csharp
foreach (var line in order.Lines)
{
    await ctx.RunStepAsync($"send-{line.Id}", step => mail.SendAsync(line, step.IdempotencyKey, ct));
}

await Task.WhenAll(order.Lines.Select(line =>
    ctx.RunStepAsync($"send-{line.Id}", step => mail.SendAsync(line, step.IdempotencyKey, ct))));
```

## ACTA0160 <a id="acta0160"></a>

**A step of one fixed name, in a permanent job that resets its state, is handed the same idempotency key at every firing.**
A step's idempotency key is made from the job and the step's name.
A `Permanent` job is one job for all its firings, and `ResetStateAsync` makes its steps run again at the next one.
A step of one fixed name there hands its body the same key each time it runs, so a provider that still holds the key answers a later firing with the first firing's result and does nothing new.

The rule reads one handler: the job declares `ScheduledDelivery.Permanent`, the handler calls `ResetStateAsync`, a `RunStepAsync` in it has a name that is a constant or an interpolation with no hole, and that step's body reads `step.IdempotencyKey`, or `step.IdempotencyKeyFor` with a constant.
A reset or a step body in a method the handler calls is not read, and neither is a reset inside a lambda or a local function, or a discriminator built at run time; a step inside a lambda is read.
The key is seen where it is read from the step's own parameter, so a read through another variable (`var s = step;`) is not.
The handler's paths are not followed, so a step on a branch that ends the job before the reset is reported too.

Put the firing or the period into the name.
A constant discriminator changes nothing, since it is the same at every firing.

```csharp
[Job("charge-plan", ScheduledDelivery = ScheduledDelivery.Permanent)]
[Schedule("monthly", "0 0 1 * *")]
public async Task Handle(JobContext ctx, CancellationToken ct)
{
    // Reported: "charge" is one name, so every month is handed the key of the first.
    await ctx.RunStepAsync("charge", step => payments.ChargeAsync(plan, step.IdempotencyKey, ct));
    await ctx.ResetStateAsync();
}
```

```csharp
    // Each firing has a step, and so a key, of its own.
    await ctx.RunStepAsync($"charge.f{ctx.FiringId:N}", step => payments.ChargeAsync(plan, step.IdempotencyKey, ct));
    await ctx.ResetStateAsync();
```

## ACTA0161 <a id="acta0161"></a>

**A name a handler records, or the discriminator of a step's key, holds a value that changes between executions.**
A step, variable, signal, timer or child is found again by its name, and the handler runs from its top on every execution: after a retry, after a wait, after a crash.
A name written with `Guid.NewGuid()`, the clock, a random number, `ctx.ExecutionNumber` or `ctx.WorkerId` can be another name on the next execution, which then finds nothing under it: a step's body runs again, a wait listens for a signal nobody raises.
The discriminator of `step.IdempotencyKeyFor` is part of the key, so a body that runs again sends the provider a key it has not seen, and the provider acts a second time.

Build a name from what stays the same for as long as the work it names is not done: the job's input, a loop's item, `ctx.FiringId` in a scheduled job.
A value that has to be generated is generated once and recorded, by a step or by `GetOrSetVariableAsync`, and a later execution reads back the recorded one, until `ResetStateAsync` clears it.
A discriminator is a fixed label for each effect of the body, or a value from the job's input.

What is reported:

- `Guid.NewGuid()` and `Guid.CreateVersion7()`;
- the clock: `DateTime.Now`, `UtcNow` and `Today`, `DateTimeOffset.Now` and `UtcNow`, `GetUtcNow`, `GetLocalNow` and `GetTimestamp` of a `TimeProvider`, `Stopwatch.GetTimestamp`, `Environment.TickCount` and `TickCount64`;
- a random number: a call on `Random` or `RandomNumberGenerator`, except on a `Random` created with a seed inside the name;
- the context's own: `ExecutionNumber`, `FailureCount`, `IsLastAttempt`, `WorkerId`, `IsOverdue` and `TimeUntilDeadline`.

Only a read written into the argument itself is reported.
A local that holds such a value is not followed, and neither is a lambda inside the argument, so `var id = Guid.NewGuid();` followed by `$"charge-{id}"` is not reported.
A value a call returns is not judged either, the context's calls included.

```csharp
// Reported: an execution that runs after this one looks for another step.
await ctx.RunStepAsync($"charge-{Guid.NewGuid()}", step => payments.ChargeAsync(order, step.IdempotencyKey, ct));

// Not reported: the id is made once, recorded, and read back by every later execution.
var chargeId = await ctx.GetOrSetVariableAsync("charge-id", () => Guid.NewGuid());
await ctx.RunStepAsync($"charge-{chargeId:N}", step => payments.ChargeAsync(order, step.IdempotencyKey, ct));
```

## ACTA0162 <a id="acta0162"></a>

**`Task.WhenAny` is given a durable wait.**
A wait that is still pending ends the attempt by throwing, so its task is finished as soon as the database has answered the call.
The task `Task.WhenAny` hands back then says nothing about which thing happened first: it is the call that came back first, or the first argument when several had.
Awaited, that task parks the job on its one wait: a sleep raced as a timeout can come due with the job still parked on the signal, and a signal the job is not parked on, raised before the attempt ended, does not wake it.
Not awaited, the handler goes on after a call that ended the attempt, and a handler that then returns fails the job at once.
A handler that returns before that call has come back succeeds, without having waited at all.

Write what the race was for:

- a wait with a deadline takes the deadline itself, `WaitSignalAsync(name, timeout)` or `WaitChildAsync(child, timeout)`, and answers an outcome that says whether it timed out;
- the first of several events is one signal that every sender raises, with a value that says which event it was.

`Task.WhenAll` is not reported: the job needs every wait handed to it and parks on one of them at a time until all are there, so a timeout on another wait is noticed only when the job next wakes.

What is reported is a call to `SleepAsync`, `SleepUntilAsync`, `WaitSignalAsync`, `WaitChildAsync`, `CallChildAsync`, `WaitChildrenAsync` or `MapAsync` that reaches `Task.WhenAny` in one of these ways:

- it is written as an argument, alone, in an array or a collection expression written there, or in a LINQ call such as `children.Select(child => ctx.WaitChildAsync(child))`;
- the argument is a local of the method that is a task, or an array or a collection of tasks, and the method puts such a call into it: by its initializer, by an assignment to it or to one of its elements, or by `Add`, `AddRange` or `Insert`, with the call at any depth of the value, a lambda handed to `Select` included;
- the call is first kept in a task local of its own, `var approved = ctx.WaitSignalAsync("approved")`, and that local is put into the raced one;
- the argument is reached from such a local, or from such a call, by an index or by calls on it: `waits[0]`, `waits.ToArray()`, `waits.Where(...)`.

What is not followed:

- a wait under an `await` in the value, as in `var outcome = await ctx.WaitChildAsync(child)`: what is put into the local is the outcome and not the task.
  An async lambda is followed all the same, since the task of `async child => await ctx.WaitChildAsync(child)` ends as its wait does;
- a local that is assigned something else, not made from the local itself, between the last wait put into it and the race;
- a task that comes through a field, a parameter or a helper, and one that passes through two locals before the raced one;
- a wait wrapped where the argument is written, in a call or a conditional (`Task.Run(async () => await ctx.WaitSignalAsync("approved"))`, `late ? wait : other`), though the same value kept in a local first is followed;
- a wait that reaches the raced local through a task local given it after its declaration (`Task approved; approved = ctx.WaitSignalAsync("approved");`).

The statements are otherwise not followed: a wait put into the local on one branch, or after the race, is reported.

```csharp
// Reported: the job parks on the call that came back first, and the hour can pass with nobody woken.
var approved = ctx.WaitSignalAsync("approved");
var deadline = ctx.SleepAsync("approval-deadline", TimeSpan.FromHours(1));
await await Task.WhenAny(approved, deadline);

// Not reported: the wait carries its own deadline.
var approval = await ctx.WaitSignalAsync("approved", TimeSpan.FromHours(1));
var timedOut = approval.TimedOut;
```

```csharp
var waits = new List<Task<JobOutcome>>();
foreach (var child in children)
{
    waits.Add(ctx.WaitChildAsync(child));
}

// Reported: the job parks on one child, which need not be the one that finishes first.
await Task.WhenAny(waits);

// Not reported: the job needs every child.
var outcomes = await Task.WhenAll(waits);
```

## ACTA0163 <a id="acta0163"></a>

**A step result, get-or-set variable, job input or job result uses `object`, `dynamic`, a value tuple, a job handle or `StagedJob`.**
The result is stored as JSON, and JSON does not say which .NET type it was written from, so by default what is stored for an `object` is read back as a `JsonElement`.
A step returns the object its body made to the attempt that runs the body, and the `JsonElement` after a retry or a wait, when the handler runs again and the stored result stands in for the body.
A cast of the result to its real type therefore works at first and throws `InvalidCastException` later.
A get-or-set variable is always read back from what is stored, so it never returns the object its factory made.
On a host without reflection, as under Native AOT, whose JSON context holds the value's type and not `object`, such a step is refused before its body runs.

Declare the type the value has.
A step whose result the handler does not use returns none: `async () => { await mail.SendAsync(message, ct); }`.
For JSON whose shape the handler does not know, declare `JsonElement`, which a host without reflection registers in its JSON context like any other type.
JSON that can be null is the exception: a null is stored as no result, so the body returns a `JsonElement?` that is null for it.
A job in flight keeps what it stored, so the type declared now must read that JSON ([Renaming a step, variable, signal or timer](./developer-guide.md#renaming-a-step-variable-signal-or-timer)).

By default a value tuple such as `(long, string)` is stored as an empty JSON object, because its items are fields and the serializer writes no field.
The attempt that runs a step's body gets the tuple the body made, and after a retry or a wait the same call returns default values, `(0, null)` for `(invoice.Id, invoice.Number)`, with no error.
A job's result that is a tuple gives every reader the default values, and a job's input that is one gives them to the handler.
The same loss affects nullable tuples, arrays, lists and dictionary values.
A tuple as a dictionary key can instead fail serialization.
Return or take a record, whose properties are stored: `return new Numbered(invoice.Id, invoice.Number);`.
`System.Tuple<...>` has properties and is stored.

A `JobHandle` cannot be read back at all, because it holds the `IJobs` its calls go through.
A step whose body is a lone enqueue, `step => jobs.EnqueueAsync(new ShipOrder(id))`, has the handle as its result: the attempt that runs the body goes on, and the next execution fails the job for good with `StepResultContractMismatchException`.
A get-or-set variable that holds a handle throws on every execution, the first included.
Await the call in a body that returns nothing, or return the handle's `JobRef`, which every applicable job lookup accepts.

The EF Core `StagedJob` returned by `db.Enqueue(...)` also cannot be restored.
After `await db.SaveChangesAsync(ct)`, return the staged job's `Ref`.
To commit the job with the step, return the receipt from `await step.EnqueueAsync(...)`.
Replay keeps its UUID and action, with `JobId` 0 and `JobRef.Ledger` null.

The analyzer checks the inferred or explicit stored type of `RunStepAsync` and `GetOrSetVariableAsync`.
It flags `object`, `object?`, `dynamic`, `JobHandle`, derived handles including `JobHandle<TResult>`, `StagedJob` and value tuples.
It follows array elements and generic type arguments, so `JobHandle[]`, `List<(long, string)>` and `Dictionary<string, object>` all count.
It does not inspect a record's properties, resolve a generic helper's type parameter or analyze a dynamically dispatched call.
The manifest generator checks the same types in each declared job input and result.
Suppressing the diagnostic on a rejected job does not add it to the manifest.
A variable written with `SetVariableAsync` and read back as `object` comes back as a `JsonElement` as well, and is not reported; neither is a tuple written with it, a tuple as a signal's payload, or a result read as a tuple.
A custom converter that restores an object can justify disabling the invocation diagnostic locally.

```csharp
// Reported: an Order on the first run, a JsonElement after a retry or a wait, and then the cast throws.
var order = (Order)await ctx.RunStepAsync<object>("load-order", async () => await orders.LoadAsync(id, ct));

// Not reported: an Order on every run.
var order = await ctx.RunStepAsync("load-order", () => orders.LoadAsync(id, ct));

// Reported: the numbers on the first run, (0, null) after a retry or a wait.
var (id, number) = await ctx.RunStepAsync("number-invoice", async () => (await NextIdAsync(ct), await NextNumberAsync(ct)));

// Not reported: a record's properties are stored.
var numbered = await ctx.RunStepAsync("number-invoice", async () => new Numbered(await NextIdAsync(ct), await NextNumberAsync(ct)));

// Reported at the handler: every reader of the job's result gets (0, null).
[Job("number-invoice")]
public Task<(long Id, string Number)> Handle(NumberInvoice input, CancellationToken ct) => ...

// Reported: the step's result is the JobHandle the enqueue answers.
await ctx.RunStepAsync("start-shipping", step => jobs.EnqueueAsync(new ShipOrder(id)));

// Not reported: the result is the job's ref, and the step's key keeps a second run of the body from enqueuing twice.
var shipping = await ctx.RunStepAsync("start-shipping", async step =>
    (await jobs.EnqueueAsync(new ShipOrder(id), o => o.IdempotencyKey(step.IdempotencyKey))).JobRef);
```

## ACTA0164 <a id="acta0164"></a>

**A resource borrowed from a step is put under a `using`.**
Acta disposes the connection, transaction and EF contexts after the step finishes, including on failure.
Disposing one at the end of the body ends its lifetime before Acta can commit.

Remove the `using`.
A command the body creates on the connection is the body's own, and a `using` on it is right.

What is reported: a `using` declaration or statement whose value is `await step.GetDbConnectionAsync()`, `await step.GetDbTransactionAsync()` or `await step.GetDbContextAsync<T>()`.
The analyzer follows conversions, parentheses, `ConfigureAwait`, `WaitAsync` and local initializers in the same block.
For example, `await using var c = await step.GetDbConnectionAsync().WaitAsync(ct);` is reported.
A possible reassignment stops the check, so `c = new SqlConnection(other); await using (c) { }` after a borrowed initializer is left alone.
The analyzer can miss an assignment of a borrowed value, disposal inside a helper or an explicit `DisposeAsync()`.
At run time, disposing a resource can fail the step even when the analyzer misses it.
If EF Core is involved, acquire the first context before asking for the connection or transaction.

```csharp
// Reported: the context is disposed before the step commits.
await using var db = await step.GetDbContextAsync<ShopDb>();

// Not reported: the step disposes the context.
var db = await step.GetDbContextAsync<ShopDb>();

// Not reported: the command is the body's own.
var connection = await step.GetDbConnectionAsync();
await using var command = connection.CreateCommand();
command.Transaction = await step.GetDbTransactionAsync();
```

## ACTA0165 <a id="acta0165"></a>

**An enqueue options builder is asynchronous.**
An async lambda or method passed as `Action<JobEnqueueOptionsBuilder>` returns at its first unfinished await.
The enqueue can then run without its key and the task it returns cannot report an exception the builder throws later.
Await the value first.

```csharp
var key = await GetKeyAsync(ct);
await step.EnqueueAsync(input, o => o.IdempotencyKey(key));
```

The analyzer checks the conversion to the action.
It cannot see asynchronous work started inside a synchronous method.
