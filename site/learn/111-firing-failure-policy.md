# How to decide what a failed firing does to its schedule

A firing that spends its retry budget returns the permanent job to `Idle`. `FiringFailurePolicy` says what happens to its schedules then: `Continue`, the default, fires the next occurrence as usual, and `Pause` pauses them, with the reason, until an operator resumes them.

## 1. Pause the schedule when a firing fails for good

A firing retries under the job's budget like any attempt. The policy applies once that budget is spent; the second job below keeps the default, `Continue`. `FailAsync` in the bodies is the program's own helper that throws, so each attempt fails and retries; it is not `ctx.FailAsync`.

The lines that matter:

```csharp
[Job(
    "sync-prices-pausing",
    MaxAttempts = 2,
    Backoff = "1s",
    FiringFailurePolicy = FiringFailurePolicyCode.Pause,
    EventRecording = EventRecordingCode.Audit
)]
```

In `firing-failure-policy.cs` (excerpt):

```csharp
private static readonly ConcurrentDictionary<string, int> FailedAttempts = new();

/// <summary>Firings of <paramref name="job"/> that spent their budget here: two failed attempts each.</summary>
public static int SpentFirings(string job) => FailedAttempts.GetValueOrDefault(job) / 2;

[Job(
    "sync-prices-pausing",
    MaxAttempts = 2,
    Backoff = "1s",
    FiringFailurePolicy = FiringFailurePolicyCode.Pause,
    EventRecording = EventRecordingCode.Audit
)]
[Schedule("every-second", "PT1S")]
public Task Pausing(CancellationToken ct) => FailAsync("sync-prices-pausing");

[Job("sync-prices-continuing", MaxAttempts = 2, Backoff = "1s", EventRecording = EventRecordingCode.Audit)]
[Schedule("every-second", "PT1S")]
public Task Continuing(CancellationToken ct) => FailAsync("sync-prices-continuing");
```

## 2. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/100-scheduling/111-firing-failure-policy
```

Its output must contain:

```text
then its schedule paused
and is still scheduled
sync-prices-continuing | active
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- `Continue`, the default, leaves the job's schedules as they are, so the next occurrence fires. `Pause` pauses every active schedule of the job, and each is resumed on its own.
- A job on a schedule runs across every deploy, for as long as the application lives. The names in `[Job("sync-prices-pausing")]` and `[Job("sync-prices-continuing")]` are stored with every job. Treat them as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/100-scheduling/111-firing-failure-policy/firing-failure-policy.cs)

Verified with every Acta release

`UseLocalDatabase` and `LearnLab` are helpers of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to start each firing of a recurring job clean](/learn/214-reset-state.md)
