# How to choose how many events a job records

`EventRecording` on the job decides which events it writes. `Audit`, the default, records every event. `Failures` records the failed and orphaned attempts, the success that recovers from a failure, what an enabled alert profile reads, a caller's controls of the job, and a schedule's pauses and manual triggers.

## 1. Record only failures for a job that runs often

Failures: a failure writes an event, and so does the success that answers one; an execution that succeeds after no failure leaves none. Use it for high-frequency definitions to keep events lean. The program also runs `audit-work` at the default level and counts the events of both.

The lines that matter:

```csharp
[Job("failures-work", EventRecording = EventRecordingCode.Failures)]
```

In `event-recording.cs` (excerpt):

```csharp
public static class FailuresWorkJob
{
    [Job("failures-work", EventRecording = EventRecordingCode.Failures)]
    public static void Handle(FailuresWork input) => Console.WriteLine($"[{input.Id}] running at Failures level");
}
```

## 2. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/400-observability-and-alerts/407-event-recording
```

Its output must contain:

```text
Audit level  -> event count: 1
Failures level -> event count: 0
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- Automatic alerts do not depend on the recording level: `Failures` records the failed, orphaned and recovery transitions as `Audit` does, so every alert profile fires the same at both.
- The names in `[Job("audit-work")]` and `[Job("failures-work")]`, and the namespace in `[assembly: JobNamespace("event-recording")]`, are stored with every job. Treat them as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `AuditWork` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `audit-work-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](/learn/502-job-versions.md).

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/400-observability-and-alerts/407-event-recording/event-recording.cs)

Verified with every Acta release

`UseLocalDatabase` is a helper of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to read Acta's metrics](/learn/417-metrics.md)
