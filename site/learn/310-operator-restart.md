# How to restart a failed job and keep its history

`RestartAsync` runs a finished job again under the same identity. The failure budget is reset, the history is appended to, steps that succeeded are not run again, and the bare lines of the handler are.

## 1. Restart the job under the same identity

RestartAsync re-arms the same job id: resets failure_count, clears retention, moves to Ready.

The lines that matter:

```csharp
var result = await jobs.RestartAsync(outcome, "operator re-ran the report after the data fix");
```

In `operator-restart.cs` (excerpt):

```csharp
FlakyReportJob.DataSourceFixed = true;

var result = await jobs.RestartAsync(outcome, "operator re-ran the report after the data fix");
Console.WriteLine($"restart result: {result.Action} status={result.Status}");

// The worker may already have claimed the row; failure_count is reset regardless of that scheduling race.
snapshot = await jobs.GetAsync(outcome);
Console.WriteLine($"immediately observed after restart: failureCount={snapshot!.FailureCount} status={snapshot.Status}");
```

## 2. The job it acts on

`operator-restart.cs` (excerpt):

```csharp
private static int _handlerEntries;

public static bool DataSourceFixed { get; set; }

// MaxAttempts=3, 0s skips backoff so the budget exhausts quickly.
[Job("flaky-report", MaxAttempts = 3, Backoff = "0s")]
public static async Task Handle(FlakyReport input, JobContext context, CancellationToken ct)
{
    Console.WriteLine($"[{input.Id}] bare handler entry #{Interlocked.Increment(ref _handlerEntries)}");
    await context.RunStepAsync(
        "prepare-report",
        (step, ct) =>
        {
            Console.WriteLine($"[{input.Id}] preparation step body invoked; its recorded success can be reused");
            return Task.CompletedTask;
        },
        ct
    );

    if (!DataSourceFixed)
    {
        throw new InvalidOperationException($"[{input.Id}] data source unavailable");
    }
    Console.WriteLine($"[{input.Id}] report generated after operator restart");
}
```

## 3. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/300-failure-and-recovery/310-operator-restart
```

Its output must contain:

```text
terminal: status=Failed failureCount=3 executionNumber=3
restart result: Applied status=Ready
immediately observed after restart: failureCount=0
[report-1] report generated after operator restart
re-run complete: status=Succeeded executionNumber=4
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- A restart keeps every succeeded step: those steps return what they computed before.
- A parent that failed on a child fails again when it is restarted alone. Restart the child, then the parent once the child has succeeded.
- `"prepare-report"` is the key to the step's stored result, which is why a restart does not prepare the report again. Rename the step and it does.
- An operator can pause, resume or restart a job long after it was enqueued, and the job asks for its handler by name. The name in `[Job("flaky-report")]` and the namespace in `Run<OperatorRestartJobs>("operator-restart")` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `FlakyReport` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `flaky-report-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](/learn/502-job-versions.md).

## The lab behind it: restart re-arms identity; it does not promise exactly once

This program is an Engineering Lab: beside the how-to it prints the rows that show what happened, and its notes weigh the design against the alternatives.

### The problem

An operator fixes an external dependency after a job exhausts its retry budget. They need to rerun the
same durable identity without erasing why it failed or accidentally assuming all handler code is safe.

### Common approaches

- Enqueue a brand-new job and correlate it manually.
- Increase automatic retries and wait.
- Repair the dependency, then restart the terminal identity.
- Perform the work manually outside the job system.

### Why this design

`RestartAsync` keeps `job_id`/`job_ref`, resets the failure budget and retention, increments later
execution numbers, and appends a restart event. Completed durable steps remain available to replay;
a failed at-most-once step runs again, while an interrupted one stays until the handler
reconciles it. A laned job can come back `Blocked` behind its lane's running job, and an `Executing` job
is refused.

### Trade-offs

Restart is not exactly-once recovery. Bare handler code and incomplete steps may execute again. Retaining
step state is useful only if step names and meanings remain compatible with the restarted job.

### Run the experiment

```bash
dotnet run --project learn/300-failure-and-recovery/310-operator-restart
```

The job fails three times, the lab marks its dependency repaired, and an operator restart succeeds.
Expected framework stack traces are suppressed so the four handler entries and durable state changes
remain readable; `events_view` retains the complete failure evidence.

### Rows to inspect

Run with `--all-columns` to execute the visible `SELECT *` Explore query first. The default Notice
queries select the fields that prove the lesson, and the text below explains their meaning.

Before/after `jobs_view` proves stable identity, a higher execution number, and reset failure count.
`steps_view` keeps the successful preparation succeeded, so it does not run again; `events_view`
appends rather than rewrites history.

### Break it

Move the simulated side effect out of `RunStepAsync` and restart again. Its console output repeats. Then
interrupt a step before completion and compare with the at-most-once lab.

### When not to use

Enqueue a new identity when the business operation itself is new or needs separate retention/audit.
Avoid restart when handler evolution makes old payloads or durable names incompatible; migrate or repair
explicitly instead.

### Source trail

- [The related Engineering Lab](https://github.com/acta-dotnet/acta/blob/main/docs/engineering-labs.md)
- [`operator-restart.cs`](https://github.com/acta-dotnet/acta/blob/main/learn/300-failure-and-recovery/310-operator-restart/operator-restart.cs)
- [`RestartJob.sqlite.sql`](https://github.com/acta-dotnet/acta/blob/main/src/Acta/Operations/Jobs/RestartJob/RestartJob.sqlite.sql)

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/300-failure-and-recovery/310-operator-restart/operator-restart.cs)

Verified with every Acta release

`UseLocalDatabase` and `LearnLab` are helpers of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to control jobs over HTTP](/learn/410-http-api-controls.md)
