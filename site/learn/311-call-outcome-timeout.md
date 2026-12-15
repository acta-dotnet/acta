# How to read the outcome of a wait that can time out

`CallAsync` answers a `JobOutcome`: whether the wait timed out, whether the job failed, and the value when it succeeded.

## 1. Bound the wait and see whether it timed out

A slow handler with a short timeout: outcome.TimedOut is true. The job keeps running on the worker; the caller just stops waiting.

The lines that matter:

```csharp
var timedOut = await jobs.CallAsync(CallOutcomeTimeoutJobs.SlowReport(), TimeSpan.FromMilliseconds(200));
Console.WriteLine($"TimedOut: {timedOut.TimedOut}");
```

In `call-outcome-timeout.cs` (excerpt):

```csharp
var jobs = host.Services.GetRequiredService<IJobs>();

Console.WriteLine("--- (a) timeout ---");

var timedOut = await jobs.CallAsync(CallOutcomeTimeoutJobs.SlowReport(), TimeSpan.FromMilliseconds(200));
Console.WriteLine($"TimedOut: {timedOut.TimedOut}");
Console.WriteLine($"Succeeded: {timedOut.Succeeded}");

Console.WriteLine("--- (b) failure ---");
```

## 2. Read a job that failed

A failing handler: Status is Failed, ThrowIfFailed throws JobFailedException, and TryGetValue is false.

The lines that matter:

```csharp
var failed = await jobs.CallAsync(CallOutcomeTimeoutJobs.FailingReport());
Console.WriteLine($"Status: {failed.Status}");
try
{
    failed.ThrowIfFailed();
}
catch (JobFailedException ex)
{
    Console.WriteLine($"ThrowIfFailed threw: {ex.GetType().Name} job={ex.JobRef} status={ex.TerminalStatus}");
}
Console.WriteLine($"TryGetValue: {failed.TryGetValue(out _)}");
```

In `call-outcome-timeout.cs` (excerpt):

```csharp
var timedOut = await jobs.CallAsync(CallOutcomeTimeoutJobs.SlowReport(), TimeSpan.FromMilliseconds(200));
Console.WriteLine($"TimedOut: {timedOut.TimedOut}");
Console.WriteLine($"Succeeded: {timedOut.Succeeded}");

Console.WriteLine("--- (b) failure ---");

var failed = await jobs.CallAsync(CallOutcomeTimeoutJobs.FailingReport());
Console.WriteLine($"Status: {failed.Status}");
try
{
    failed.ThrowIfFailed();
}
catch (JobFailedException ex)
{
    Console.WriteLine($"ThrowIfFailed threw: {ex.GetType().Name} job={ex.JobRef} status={ex.TerminalStatus}");
}
Console.WriteLine($"TryGetValue: {failed.TryGetValue(out _)}");

Console.WriteLine("--- (c) success ---");
```

## 3. Take the value of a job that succeeded

On success, ValueOrThrow returns the handler's result, here the `ReportResult("all clear")` the job returns.

The lines that matter:

```csharp
var success = await jobs.CallAsync(CallOutcomeTimeoutJobs.SuccessReport());
Console.WriteLine($"Succeeded: {success.Succeeded}");
var result = success.ValueOrThrow();
```

In `call-outcome-timeout.cs` (excerpt):

```csharp
Console.WriteLine("--- (c) success ---");

var success = await jobs.CallAsync(CallOutcomeTimeoutJobs.SuccessReport());
Console.WriteLine($"Succeeded: {success.Succeeded}");
var result = success.ValueOrThrow();
Console.WriteLine($"ValueOrThrow: {result.Summary}");

await host.StopAsync();
```

## 4. The job it acts on

`call-outcome-timeout.cs` (excerpt):

```csharp
public static class SlowReportJob
{
    [Job("slow-report")]
    public static async Task<ReportResult> Handle(SlowReport input, CancellationToken ct)
    {
        await Task.Delay(TimeSpan.FromSeconds(30), ct);
        return new ReportResult("done");
    }
}
```

## 5. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/300-failure-and-recovery/311-call-outcome-timeout
```

Its output must contain:

```text
TimedOut: True
Status: Failed
ThrowIfFailed threw: JobFailedException
TryGetValue: False
ValueOrThrow: all clear
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- The names in `[Job("slow-report")]`, `[Job("failing-report")]` and `[Job("success-report")]`, and the namespace in `[assembly: JobNamespace("call-outcome-timeout")]`, are stored with every job. Treat them as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `ReportResult` is stored with each job as its result. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `slow-report-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](/learn/502-job-versions.md).

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/300-failure-and-recovery/311-call-outcome-timeout/call-outcome-timeout.cs)

Verified with every Acta release

`UseLocalDatabase` is a helper of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to enqueue many jobs in one round trip](/learn/019-batch-enqueue.md)
