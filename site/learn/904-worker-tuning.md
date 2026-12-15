# How to set how many jobs a worker runs at once

`MaxConcurrentExecutors` caps how many jobs one worker runs at once, and `Advanced.SafetyPollInterval` bounds how long an idle worker sleeps between looks at the database.

## 1. Cap how many jobs the worker runs at once

Cap simultaneous in-flight executions at Cap. Each claim takes only as many rows as there are free executors, so excess work stays Ready in the database until an executor frees. Lowering the ceiling below the default starting pool clamps the start down to match; set MinConcurrentExecutors to the same value when raising a fixed pool above the default start. The program sets `Cap` to 3.

The lines that matter:

```csharp
o.MaxConcurrentExecutors = Cap;
```

In `worker-tuning.cs` (excerpt):

```csharp
builder.Services.AddActa(j =>
{
    j.UseLocalDatabase(builder.Configuration);

    j.ConfigureOptions(o =>
    {
        o.MaxConcurrentExecutors = Cap;

        o.Advanced.SafetyPollInterval = TimeSpan.FromSeconds(1);
    });

    j.AddWorker<WorkerTuningJobs>();
});
```

## 2. Bound how long an idle worker sleeps

Upper bound on idle claim-loop sleep. 1s is the default and the minimum (the validator rejects lower values as a DB-traffic guard). An enqueue wakes the worker at once, so the interval only matters for work nothing announced.

The lines that matter:

```csharp
o.Advanced.SafetyPollInterval = TimeSpan.FromSeconds(1);
```

In `worker-tuning.cs` (excerpt):

```csharp
builder.Services.AddActa(j =>
{
    j.UseLocalDatabase(builder.Configuration);

    j.ConfigureOptions(o =>
    {
        o.MaxConcurrentExecutors = Cap;

        o.Advanced.SafetyPollInterval = TimeSpan.FromSeconds(1);
    });

    j.AddWorker<WorkerTuningJobs>();
});
```

## 3. The job it acts on

`worker-tuning.cs` (excerpt):

```csharp
public static int Completed => Volatile.Read(ref _completed);
public static int PeakConcurrency => Volatile.Read(ref _peak);

// Each handler holds its executor for 50 ms - long enough that Cap parallel handlers
// overlap and the peak counter exceeds 1.
[Job("slow-task")]
public static async Task Handle(SlowTask input, CancellationToken ct)
{
    // Increment active count; update peak if this is a new high.
    var active = Interlocked.Increment(ref _active);
    int peak;
    do
    {
        peak = Volatile.Read(ref _peak);
        if (active <= peak)
            break;
    } while (Interlocked.CompareExchange(ref _peak, active, peak) != peak);

    Console.WriteLine($"[{input.Id}] started (active={active})");

    await Task.Delay(50, ct);

    Interlocked.Decrement(ref _active);
    Interlocked.Increment(ref _completed);
    Console.WriteLine($"[{input.Id}] done");
}
```

## 4. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/900-runtime-and-tuning/904-worker-tuning
```

Its output must contain:

```text
Peak observed concurrency: 3 (cap=3).
Concurrency cap respected: True
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- Leave `MaxConcurrentExecutors` and `MinConcurrentExecutors` unset unless a worker must not pass a count, as this one must not. Unset, a worker starts with `MinConcurrentExecutors` (`clamp(ProcessorCount * 4, 8, 64)`) executors and doubles them up to `MaxConcurrentExecutors` (`clamp(ProcessorCount * 16, 32, 256)`) while that finishes more work. `MaxConcurrentExecutors` is a ceiling (lowering it below the default start clamps the start down to match); set `MinConcurrentExecutors` and `MaxConcurrentExecutors` to the same value for a fixed pool. Each `AddWorker` in a process is a worker of its own. `Advanced.SafetyPollInterval` is one second by default and at least 100 ms.
- The name in `[Job("slow-task")]` and the namespace in `[assembly: JobNamespace("worker-tuning")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `SlowTask` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `slow-task-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](/learn/502-job-versions.md).

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/900-runtime-and-tuning/904-worker-tuning/worker-tuning.cs)

Verified with every Acta release

`UseLocalDatabase` is a helper of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.
