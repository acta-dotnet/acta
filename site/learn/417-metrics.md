# How to read Acta's metrics

Acta counts what its workers do on one .NET meter, `Acta`. This program listens to it directly and prints two instruments; an app sends the same meter to its monitoring through OpenTelemetry.

## 1. Listen to the meter named Acta

Every instrument Acta publishes is on this one meter. With OpenTelemetry the line is `metrics.AddMeter("Acta")` inside `AddOpenTelemetry().WithMetrics(...)`, and the exporter you chose does the rest. A `MeterListener` reads the same measurements with no package at all.

The lines that matter:

```csharp
using var listener = new MeterListener();
listener.InstrumentPublished = (instrument, meter) =>
{
    if (instrument.Meter.Name == "Acta")
    {
        meter.EnableMeasurementEvents(instrument);
    }
};
```

In `metrics.cs` (excerpt):

```csharp
[assembly: JobNamespace("metrics")]

var executions = new ConcurrentDictionary<string, long>();
var durations = new ConcurrentBag<double>();

using var listener = new MeterListener();
listener.InstrumentPublished = (instrument, meter) =>
{
    if (instrument.Meter.Name == "Acta")
    {
        meter.EnableMeasurementEvents(instrument);
    }
};
```

## 2. Read an instrument and its tags

`acta.executions` counts finished executions, and its `outcome` tag says how each ended. It also carries `namespace` and `job_name`, so a dashboard can split it by job. `acta.executions.duration` is how long each handler ran, in milliseconds. Acta's own jobs in the namespace, such as the alert pass, report on the same instruments, so this program keeps the measurements of its own job.

The lines that matter:

```csharp
listener.SetMeasurementEventCallback<long>(
    (instrument, count, tags, _) =>
    {
        if (instrument.Name == "acta.executions" && Tag(tags, "job_name") == "resize-image")
        {
            executions.AddOrUpdate(Tag(tags, "outcome")!, count, (_, total) => total + count);
        }
    }
);
listener.SetMeasurementEventCallback<double>(
    (instrument, milliseconds, tags, _) =>
    {
        if (instrument.Name == "acta.executions.duration" && Tag(tags, "job_name") == "resize-image")
        {
            durations.Add(milliseconds);
        }
    }
);
listener.Start();

static string? Tag(ReadOnlySpan<KeyValuePair<string, object?>> tags, string name)
{
    foreach (var tag in tags)
    {
        if (tag.Key == name)
        {
            return tag.Value as string;
        }
    }

    return null;
}
```

In `metrics.cs` (excerpt):

```csharp
listener.SetMeasurementEventCallback<long>(
    (instrument, count, tags, _) =>
    {
        if (instrument.Name == "acta.executions" && Tag(tags, "job_name") == "resize-image")
        {
            executions.AddOrUpdate(Tag(tags, "outcome")!, count, (_, total) => total + count);
        }
    }
);
listener.SetMeasurementEventCallback<double>(
    (instrument, milliseconds, tags, _) =>
    {
        if (instrument.Name == "acta.executions.duration" && Tag(tags, "job_name") == "resize-image")
        {
            durations.Add(milliseconds);
        }
    }
);
listener.Start();

static string? Tag(ReadOnlySpan<KeyValuePair<string, object?>> tags, string name)
{
    foreach (var tag in tags)
    {
        if (tag.Key == name)
        {
            return tag.Value as string;
        }
    }

    return null;
}

var builder = Host.CreateApplicationBuilder(args);
```

## 3. The job it acts on

`metrics.cs` (excerpt):

```csharp
public static class ResizeImageJob
{
    [Job("resize-image", MaxAttempts = 2, Backoff = "0s")]
    public static Task Handle(ResizeImage image, JobContext ctx)
    {
        if (image.File == "broken-once.png" && ctx.ExecutionNumber == 1)
        {
            throw new InvalidOperationException("the file was still being uploaded");
        }
        return Task.CompletedTask;
    }
}
```

## 4. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/400-observability-and-alerts/417-metrics
```

Its output must contain:

```text
acta.executions: failed 1, succeeded 4
acta.executions.duration: 5 measurements
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- Acta publishes on one .NET meter, `Acta`. `AddMeter("Acta")` adds it to an OpenTelemetry pipeline, and the exporter the app already uses carries it from there.
- `acta.executions` counts finished executions and tags each with its `outcome`: succeeded, failed, rescheduled, slept, suspended, cancelled, or paused. A job that fails once and then succeeds counts twice, once under each.
- Every instrument but `acta.completions.unsettled` carries a `namespace` tag, and the ones that measure a job carry its `job_name` too, so one chart can be split by job.
- Each instrument declares its own unit: milliseconds for the timings, and seconds for the two lags that can run to hours, `acta.alerts.lag` and `acta.schedule.due.age`. The whole list is in [the operator guide](https://github.com/acta-dotnet/acta/blob/main/docs/operator-guide.md#metrics).
- A listener that throws loses that one measurement and nothing else: the worker keeps running jobs.
- The name in `[Job("resize-image")]` and the namespace in `[assembly: JobNamespace("metrics")]` are stored with every job, and both appear as tag values. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `ResizeImage` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `resize-image-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](/learn/502-job-versions.md).

## Check yourself

1. Four jobs run. One of them fails on its first execution and succeeds on its second. What does `acta.executions` add up to?
   - a) 4: one for each job
   - b) 5: one for each execution
   - c) 1: only failures are counted
   - Answer: b. The counter counts executions, not jobs: four tagged `succeeded` and one tagged `failed`.

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/400-observability-and-alerts/417-metrics/metrics.cs)

Verified with every Acta release

`UseLocalDatabase` is a helper of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to get an alert when a job fails](/learn/406-automatic-failure-alerts.md)
