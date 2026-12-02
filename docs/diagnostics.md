# Job-authoring diagnostics

The `[Job]` source generator reports every problem it finds in a handler, a schedule, or a
payload-format declaration as a compiler diagnostic with an `ACTA01xx` id, and two analyzers in the same
package report a catch in handler code that can take Acta's control flow, and a recorded name that can never be valid. Each
section below is one id: what the generator found, what to change, and the smallest example that
clears it. The message you see in the build output names the exact member and variant; the id is
the same for every variant of a section. An error stops the manifest from being generated for the
offending job, except ACTA0107, which stops the build and keeps the job; a warning leaves the manifest usable.

The families `ACTA02xx` (code families), `ACTA04xx` (schema model), and `ACTA05xx` (projections)
belong to Acta's own build and never fire in an application.

## ACTA0101 <a id="acta0101"></a>

**Duplicate `[Job]` name within the manifest.** Two handlers in one namespace declare the same job
name. The name is the durable contract the engine, the dashboard, and SQL address, so it is unique
per manifest.

Rename one of them. The names are dotted kebab-case, so `send-invoice` and `send-invoice.v2` are
two jobs.

```csharp
[Job("send-invoice")]        public static Task Send(SendInvoice input) => ...;
[Job("send-invoice.v2")]     public static Task SendV2(SendInvoiceV2 input) => ...;   // was a second "send-invoice"
```

## ACTA0102 <a id="acta0102"></a>

**Invalid `[Job]` name.** A name is dotted kebab-case: segments of `[a-z][a-z0-9-]*` joined by `.`,
no trailing dash, at most 128 characters, and `sys` or a `sys.` prefix is reserved for the system jobs.

Lowercase it, join words with dashes, and keep version suffixes as `.v2` or `-v2`.

```csharp
[Job("ship-order")]          // not "ShipOrder", "ship_order", or "sys.ship"
```

## ACTA0103 <a id="acta0103"></a>

**Invalid handler signature.** The message names the variant. The canonical shape is
`Handle(TIn, JobContext, CancellationToken)`, where the input comes first, `JobContext` and
`CancellationToken` are optional and in that order, and an async handler returns `Task`,
`Task<TResult>`, `ValueTask`, or `ValueTask<TResult>`.

The variants and their fixes:

- Parameters out of order, or a parameter after `JobContext` or `CancellationToken`: input first,
  then the two optional ones. Dependencies come through the constructor, not the method.
- A second `JobContext` or `CancellationToken`: a handler takes at most one of each.
- A `ref`, `out`, `in`, or `ref readonly` parameter: the generated manifest passes every argument
  by value, so drop the modifier.
- `async void`: return `Task` or `ValueTask`, so the engine can await the attempt.
- A nested awaitable such as `Task<Task<T>>`: return the inner shape, `Task<T>`.
- An interface parameter among several inputs: the generated argument record serializes every
  parameter as input, and an interface reads as a dependency. Inject it through the constructor.
- A framework type as the input (`JobContext`, `CancellationToken`, a task): the first parameter is
  `TIn`; a payload-less job takes a parameterless record such as `record Reconcile;`.
- A non-ASCII type name on the input or the result: contract type names are stored in ASCII columns.
- A generic method, or a method in a generic type: every handler resolves to one closed handler type,
  `TIn`, and optional `TResult`.
- A `private`, `protected`, or `private protected` method or containing type: the generated manifest
  calls the handler from a class of its own, so both are `public`, `internal`, or `protected internal`.
- An instance method of a struct: a handler instance comes from DI or is built for the attempt, so
  make the method `static` or the type a class.
- `JobContext` on a synchronous handler: the calls on the context are asynchronous, so a handler that
  takes it returns an awaitable.

```csharp
public sealed class InvoiceHandlers(InvoiceService invoices)
{
    [Job("send-invoice")]
    public Task Handle(SendInvoice input, JobContext ctx, CancellationToken ct) => invoices.SendAsync(input, ct);
}
```

## ACTA0104 <a id="acta0104"></a>

**Duplicate input type (warning).** Two handlers in one namespace take the same input type, so the typed enqueue
`jobs.EnqueueAsync(new SendInvoice(...))` cannot pick one. The manifest is still generated.

Give each job its own input record, or enqueue those jobs through the generated call, which names
the job: `jobs.EnqueueAsync(ShippingJobs.SendInvoice(new SendInvoice(...)))`.

## ACTA0105 <a id="acta0105"></a>

**Invalid `[Job]` or `[Schedule]` policy value.** A duration argument such as `Backoff`,
`ExecutionTimeout`, `Deadline`, `JobRetention`, or a schedule's `ExpireAfter` is not a non-negative
Acta duration, or a numeric knob such as `MaxAttempts` or `ConcurrencyLimit` is out of bounds, or a
code argument is undefined. The framework default applies until it is corrected.

Durations are a number and a lowercase unit (`30s`, `5m`, `2h`, `1d`) or ISO 8601 (`PT5M`); a
backoff curve is `"1m..1d x2 ~10%"`. `JobRetention` alone also takes `"never"`, in lowercase.

```csharp
[Job("sync-crm", MaxAttempts = 5, Backoff = "30s..10m x2")]
```

## ACTA0106 <a id="acta0106"></a>

**Generated member name collision (warning).** Each job becomes a member of the manifest, named by
removing the separators from its name and ignoring case, so `send-mail` and `sendmail` collide, and
so does a job named `descriptors`. The colliding members are left out of the manifest; the jobs
are still deployed and run.

Rename the job so the derived member is unique.

## ACTA0107 <a id="acta0107"></a>

**Several input parameters under Native AOT.** A handler that takes several input parameters travels
as an input record the generator writes, and System.Text.Json's source generator never sees a type
another generator emits, so no `JsonSerializerContext` can describe it and the first enqueue under
Native AOT would throw. The generator reports it in a project where the AOT analyzer runs
(`PublishAot` or `IsAotCompatible`). The job is still in the manifest.

Declare the input record, give the handler that one parameter, and add the record to the context you
pass to `UseJsonPayloads`.

```csharp
public sealed record SendInvoice(string Customer, decimal Amount);

[Job("send-invoice")]
public static Task Handle(SendInvoice input, CancellationToken ct) => Task.CompletedTask;
```

## ACTA0108 <a id="acta0108"></a>

**A schedule faster than once a minute (warning).** Every firing writes events, which are kept for
`JobsOptions.Retention`, 90 days by default, so a job on a five-second schedule keeps millions of event
rows. The warning names the job's fastest such schedule: an interval under a minute, with how many times
a year it fires, or a cron that can fire more than once a minute: `@every_second`, or one whose seconds
field is more than one plain number. The job is still in the manifest.

State what Acta keeps on the `[Job]`: a permanent job states `EventRecording`, and a per-occurrence job,
which makes a new job per firing, states `EventRecording` and `JobRetention`. Any value clears the warning.

```csharp
[Job("sync-orders", EventRecording = EventRecordingCode.Failures)]
[Schedule("every-5s", "PT5S")]
public Task Sync(JobContext ctx, CancellationToken ct) => ...;
```

## ACTA0121 <a id="acta0121"></a>

**Invalid `[Schedule]` declaration.** The variants: a `[Schedule]` on a method without `[Job]`; a
schedule name that is not dotted kebab-case or uses the reserved `sys.` prefix; the same schedule
name twice on one job; a blank expression; a `Lane` on a scheduled job, since a permanent job
never finishes and would hold the lane forever; a blank `Environments` entry.

```csharp
[Job("nightly-close")]
[Schedule("nightly", "0 2 * * *", TimeZoneId = "Europe/Ljubljana")]
public Task Close(NightlyClose input, CancellationToken ct) => ...;
```

## ACTA0122 <a id="acta0122"></a>

**Invalid schedule expression.** The expression is neither a cron expression in the Cronos dialect
(5 or 6 fields) nor an interval of whole milliseconds and at least one second, since an occurrence is
stored at millisecond precision. An interval's largest unit is the day: `"P1M"` and `"P1Y"` are refused,
because a month and a year have no fixed length. `Cron.Hourly` and the other `Cron` constants are
known-good cron strings; an interval is `"5m"`, `"PT5M"`, or `"P1D"`.

## ACTA0123 <a id="acta0123"></a>

**A scheduled handler's input cannot be constructed.** A scheduled job, permanent or per-occurrence,
seeds its input from `new TIn()` when the definition deploys, the same for every occurrence, so a
`[Schedule]` handler's input needs an accessible parameterless constructor, and a
handler taking several input parameters cannot carry a schedule, since its generated argument
record has none.

Use a parameterless record for the input: `public sealed record NightlyClose;`.

## ACTA0124 <a id="acta0124"></a>

**Invalid `[Schedule]` policy value.** `MaxOutstanding` below 1, or a `FullBehavior` or
`MisfireStrategy` that is not one of the code's members. The strategies are `Skip`, `CatchUpOnce`,
`CatchUpLatest`, and `CatchUpAll`; the behaviors `Wait` and `Skip`.

## ACTA0125 <a id="acta0125"></a>

**`MaxOutstanding` on a permanent definition.** A definition with the default `Permanent` delivery
fires through one permanent job that holds one occurrence at a time, so its schedules allow exactly 1.
Drop the argument, or declare `[Job(ScheduledDelivery = ScheduledDeliveryCode.PerOccurrence)]` under a
new job name, since delivery is immutable once deployed.

## ACTA0126 <a id="acta0126"></a>

**Incomplete `[Schedule]` expiration.** `ExpireAfter` and `ExpireAction` go together: an age of at
least one second, and `Continue` or `Pause`.

```csharp
[Schedule("hourly", Cron.Hourly, ExpireAfter = "1h", ExpireAction = ScheduleExpireActionCode.Continue)]
```

## ACTA0127 <a id="acta0127"></a>

**Incomplete `[Schedule]` source.** A schedule's occurrences come from one source: a cron or
interval expression, or a calendar named by `Calendar`, never both and never neither. A `Calendar`
or `Availability` name is dotted kebab-case. The build does not check that the catalog publishes
the name; a deploy does.

```csharp
[Schedule("business-day", Calendar = "settlement-days")]                       // calendar as the source
[Schedule("quarter-hourly", "*/15 * * * *", Availability = "office-hours")]    // expression, filtered by availability
```

## ACTA0129 <a id="acta0129"></a>

**Incomplete `[Schedule]` bounds.** `StartAtUtc` and `EndBeforeUtc` are UTC instants written with a
`Z`, `yyyy-MM-ddTHH:mm:ssZ`. The schedule's occurrences fall in [start, end), so when both are given
the start is earlier than the end.

```csharp
[Schedule("year-end-push", Cron.Hourly, StartAtUtc = "2027-12-01T00:00:00Z", EndBeforeUtc = "2028-01-01T00:00:00Z")]
```

## ACTA0131 <a id="acta0131"></a>

**Invalid `[JobPayloadFormatDeclaration]`.** A custom format uses an id in 128..255 (0..127 are
Acta's), a dotted kebab-case name of at most 64 characters that is not `json`, `bytes`, or `none`,
an id and a name unique in the compilation, and it decorates the class that implements
`IJobPayloadSerializer` for the format.

## ACTA0132 <a id="acta0132"></a>

**Invalid `[Job]` payload-format usage.** `Format` sets input and result together, so it is not
combined with `InputFormat` or `ResultFormat`; `ResultFormat` has no meaning on a handler that
returns nothing; a handler taking several input parameters travels as one generated record, which
only JSON or a custom format can carry; and a format name must be a built-in or a declaration in
the compilation.

## ACTA0142 <a id="acta0142"></a>

**Invalid duration unit.** Acta durations use lowercase `ms`, `s`, `m`, `h`, and `d`; there are no
calendar units, so a month or a year is written as days, and `1M` is not a minute.

## ACTA0151 <a id="acta0151"></a>

**A catch can take Acta's control flow.** A wait, a sleep, `RescheduleAsync` and `PauseAsync` end the
attempt by throwing a `JobControlException`, which the worker turns into the job's next state. A
catch around such a call, a helper handed the context, or a pipeline behavior's `next()`, that
catches it (`catch`, `catch (Exception)`, `catch (ActaException)`, `catch (JobControlException)`)
and whose filter can let it in, runs code the call should have held back; if the handler then
returns, the attempt fails. Let it through, or filter on `ctx.EndsJob(ex)` to compensate only when a
failure ends the job:

```csharp
catch (Exception ex) when (ex is not JobControlException)
catch (Exception ex) when (ctx.EndsJob(ex))
```

A catch that only observes, with no `await` in it and a rethrow at its end, is not reported, and
neither is one for `ctx.FailAsync` or `CancelAsync`, which end the job. Awaited work that must run however the
attempt ends, such as a pipeline behavior writing its own outcome row, goes in a `finally`, which lets the control
flow through and also runs when a wait suspends the job:

```csharp
try { await next(); }
finally { await outcomes.CloseAsync(runId); }
```

## ACTA0152 <a id="acta0152"></a>

**A name a handler records can never be valid.** A step, variable, signal, timer, child or group name is dotted
kebab, `[a-z][a-z0-9-]*` segments joined by `.`, at most 128 characters, and not `sys` or under `sys.`. A name that
breaks the rule fails its job at once, on the first attempt, so the build refuses one it can already see is
broken: a constant, or an interpolation whose own text is (a `/`, an `_`, an empty segment, a segment that starts
with a digit), or a segment that opens with a number-typed hole (`$"batch.{n}"` with an `int n`), since a number
never starts with a letter. A name built wholly at run time is checked only when the job runs.

Put a letter before an id that can start with a digit: `$"apply-{grantId}"`, `$"batch.n{n}"`,
`$"plan.f{ctx.FiringId:N}"`.

## ACTA0153 <a id="acta0153"></a>

**Invalid job namespace.** The name a `[JobNamespace(...)]` gives, on the assembly or on a class, is the namespace its
jobs run in, and the generated manifest is named for it. It is dotted kebab-case: segments of `[a-z][a-z0-9-]*` joined by
`.`, no trailing dash, at most 64 characters, and `sys` or a `sys.` prefix is reserved for the system namespace. No
manifest is generated until it is corrected.

```csharp
[assembly: JobNamespace("payments")]       // not "payments_v2", "sys.payments", or "9-payments"
[JobNamespace("cards")]                    // the same rule on a class
```

## ACTA0154 <a id="acta0154"></a>

**A project with jobs declares no namespace.** The name `[assembly: JobNamespace(...)]` gives is the namespace every
job of the project is stored under, and the generated manifest is named for it, so a project with a `[Job]`, no such
line and no `[JobNamespace(...)]` on a class gets no manifest. The error is reported once, at the project's first `[Job]`. Add the line once in the
project, with the name its jobs are stored under: a project that ran its worker with `Run<T>("payments")` declares
`"payments"`, because its stored jobs are under that name.

```csharp
[assembly: JobNamespace("payments")]       // the name the project's jobs are stored under
```

## ACTA0155 <a id="acta0155"></a>

**A job's class declares no namespace, and the project has no default.** Some classes of the project declare
`[JobNamespace(...)]`, and this job's class does not, nor does a class it is nested in, nor the assembly, so the job has
no namespace to run in. A base class's declaration does not count, since a derived class does not inherit it. No
manifest is generated. The error is reported once per such class, at its first `[Job]`.

Add `[JobNamespace(...)]` to the class, or `[assembly: JobNamespace(...)]` with the namespace of every class that
declares none.

```csharp
[JobNamespace("payouts")]                  // the namespace this class's jobs are stored under
public sealed class PayoutJobs(Bank bank)
{
    [Job("send-payout")]
    public Task Send(SendPayout input, CancellationToken ct) => bank.PayAsync(input, ct);
}
```

## ACTA0156 <a id="acta0156"></a>

**Two namespaces give their manifests one name.** Each namespace of a project gets a manifest named for it, the name in
Pascal case plus `Jobs`, so `a.b` and `a-b` both make `ABJobs`; names that differ only in case, as `ab` and `a.b` make,
collide too. The error is reported at each namespace's declaration, and no manifest is generated.

Rename all but one of the namespaces, so that each has a manifest of its own.

```csharp
[JobNamespace("orders.eu")]                // OrdersEuJobs
[JobNamespace("orders.eu-archive")]        // not "orders-eu", which also makes OrdersEuJobs
```
