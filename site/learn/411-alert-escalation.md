# How to escalate an alert as failures add up

Automatic failure alerts escalate in stages: the first failure, the failure count reaching `AlertFailureThreshold`, and the final failure when the retry budget is spent.

## 1. Set the failure count that escalates

AlertFailureThreshold = 2: the ThresholdReached alert fires when OccurrenceCount reaches 2. It is a `JobsOptions` setting for the whole host, 3 by default.

The lines that matter:

```csharp
j.ConfigureOptions(o => o.AlertFailureThreshold = 2);
```

In `alert-escalation.cs` (excerpt):

```csharp
var builder = Host.CreateApplicationBuilder(args);

builder.Services.UseActa(j =>
{
    j.UseLocalDatabase(builder.Configuration);

    j.ConfigureOptions(o => o.AlertFailureThreshold = 2);

    j.AddWorker<AlertEscalationJobs>();
});

using var host = builder.Build();
await host.StartAsync();
```

## 2. Read each stage as an alert of its own kind

The `sys.alerts` sweep writes them once a minute, so they appear after the failures, not with them.

The lines that matter:

```csharp
foreach (var alert in alertItems.OrderBy(a => a.CreatedAtUtc))
{
    Console.WriteLine($"  [{alert.Severity}] {alert.Kind} x{alert.OccurrenceCount} channel='{alert.ChannelName}'");
}
```

In `alert-escalation.cs` (excerpt):

```csharp
Console.WriteLine($"alerts ({alertItems.Count}):");

foreach (var alert in alertItems.OrderBy(a => a.CreatedAtUtc))
{
    Console.WriteLine($"  [{alert.Severity}] {alert.Kind} x{alert.OccurrenceCount} channel='{alert.ChannelName}'");
}

await host.StopAsync();
```

## 3. The job it acts on

`alert-escalation.cs` (excerpt):

```csharp
public sealed class UnstableReportJob
{
    // AlertProfile = OnFailure (default): the first failure raises a FirstFailure alert and repeats count
    // up on it, the count reaching AlertFailureThreshold raises ThresholdReached, and the last attempt
    // raises FinalFailure.
    [Job("unstable-report", MaxAttempts = 4, Backoff = "0s")]
    public static Task Handle(UnstableReport input, CancellationToken ct)
    {
        Console.WriteLine($"[{input.Name}] attempt failed");
        throw new InvalidOperationException($"report {input.Name} unavailable");
    }
}
```

## 4. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/400-observability-and-alerts/411-alert-escalation
```

Its output must contain:

```text
job reached Failed
] FirstFailure x
] ThresholdReached x
] FinalFailure x
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- An automatic alert is an incident: one open alert for a job, a kind and a reason. A repeat folds into it and raises its occurrence count, the job's next success resolves it, and a later failure opens a new one.
- The name in `[Job("unstable-report")]` and the namespace in `[assembly: JobNamespace("alert-escalation")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `UnstableReport` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `unstable-report-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](/learn/502-job-versions.md).

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/400-observability-and-alerts/411-alert-escalation/alert-escalation.cs)

Verified with every Acta release

`UseLocalDatabase` is a helper of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to test a handler with the test host](/learn/801-testing-jobs.md)
