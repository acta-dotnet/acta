# How to wait for time to pass without a running process

A named sleep stores the due time, frees the worker, and wakes the job when the time comes.

## 1. Sleep by name in the handler

`SleepAsync` stores the due time as a row, frees the worker, and ends this execution. When the time comes the handler runs again from its first line, and the sleep, now over, lets it carry on.

The lines that matter:

```csharp
await context.SleepAsync("cool-down", TimeSpan.FromSeconds(input.CoolDownSeconds), ct: ct);
```

In `durable-sleep.cs` (excerpt):

```csharp
public sealed class FollowUpJob
{
    [Job("send-follow-up")]
    public async Task Handle(SendFollowUp input, JobContext context, CancellationToken ct)
    {
        Console.WriteLine($"[{input.UserEmail}] handler entered; preserving the cool-down in a durable timer");

        await context.SleepAsync("cool-down", TimeSpan.FromSeconds(input.CoolDownSeconds), ct: ct);

        // Durable sleep preserves when work becomes due; it does not make a later external delivery exactly once.
        Console.WriteLine($"[{input.UserEmail}] follow-up is due; delivery still needs its own idempotency policy");
    }
}
```

## 2. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/200-durable-execution/205-durable-sleep
```

Its output must contain:

```text
preserving the cool-down in a durable timer
follow-up is due; delivery still needs its own idempotency policy
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- `Task.Delay` holds a worker and dies with the process. A durable sleep frees the worker and survives a deploy.
- Bare code before the sleep runs again when the job wakes. Put work that must not repeat in a step.
- The job wakes as precisely as the database clock and the worker's polling allow, not to the millisecond.
- To start a whole job later, instead of pausing inside one, see [run a job once, later](/learn/011-delayed-job.md).
- `"cool-down"` names the timer a follow-up sleeps on. A renamed timer is a different timer, so let the sleeping jobs finish before you rename it.
- A job that waits for a signal or a timer can stay stored for days. The name in `[Job("send-follow-up")]` is stored with every job. Treat it as permanent once jobs exist under it: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `SendFollowUp` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `send-follow-up-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](/learn/502-job-versions.md).

## Check yourself

1. The job sleeps once and then finishes. How many times does the line `handler entered` print?
   - a) Once
   - b) Twice
   - c) Three times
   - Answer: b. The line stands before the sleep and outside any step, so it runs on the first execution and again when the job wakes and the handler starts from the top.
2. The app is stopped an hour into a three-day sleep and started again the next morning. What happens to the job?
   - a) The three days start over
   - b) Nothing is lost: the due time is a row, and the job wakes when it comes
   - c) The job fails
   - Answer: b. The due time is stored once, in the database. Any worker that is running when it comes picks the job up.

## The lab behind it: durable sleep preserves an intention

This program is an Engineering Lab: beside the how-to it prints the rows that show what happened, and its notes weigh the design against the alternatives.

### The problem

A process-local delay preserves a continuation only while that process lives. Long delays also tie the
design to one in-memory execution even though no useful work is happening.

### Common approaches

- `Task.Delay` or `PeriodicTimer` inside a live process.
- Self-reschedule and re-check readiness in the handler.
- Persist a named durable timer checkpoint.
- Let an external scheduler enqueue future work.

### Why this design

`SleepAsync` stores the due instant, re-arms the job for the future, clears its worker lease, and ends the
execution. When due, the handler re-enters and the elapsed named timer lets it continue.

### Trade-offs

Re-entry starts at the top; bare code before the sleep runs again. Wake-up precision is bounded by the
database clock and worker polling/wakeup behavior, and every timer adds durable rows and scheduling work.
Code after the sleep can also repeat if the process dies after its external side effect but before job
completion. Durable sleep preserves a due intention; it does not make later delivery exactly once.

### Run the experiment

```bash
dotnet run --project learn/200-durable-execution/205-durable-sleep
```

The lab uses a three-second timer so both phases finish quickly.

### Rows to inspect

Run with `--all-columns` to execute the visible `SELECT *` Explore query first. The default Notice
queries select the fields that prove the lesson, and the text below explains their meaning.

`jobs_view` shows a future `next_run_at_utc` and no lease while `checkpoints_view` carries the timer.
The same job later reaches done with a higher execution number. Views are for operations and learning;
application code should normally use `IJobs`.

### Break it

Run a real process boundary against one configured database:

```bash
dotnet run --project learn/200-durable-execution/205-durable-sleep -- start
dotnet run --project learn/200-durable-execution/205-durable-sleep -- inspect <printed-job-ref>
dotnet run --project learn/200-durable-execution/205-durable-sleep -- recover <printed-job-ref>
```

`start` persists a fifteen-second timer and exits. `inspect` starts no worker and proves the same job is
still stored without a lease. `recover` enqueues nothing: it starts a worker and waits for that exact
identity to re-enter and finish. Contrast this with `Task.Delay`, whose process-local continuation would
have disappeared.

### When not to use

Use `Task.Delay` for short process-local pacing that need not survive restart. Use an external scheduler
when another system owns the timing. Self-reschedule is clearer when each wake must re-check a changing
condition rather than merely wait for an instant.

### Source trail

- [The related Engineering Lab](https://github.com/acta-dotnet/acta/blob/main/docs/engineering-labs.md)
- [`durable-sleep.cs`](https://github.com/acta-dotnet/acta/blob/main/learn/200-durable-execution/205-durable-sleep/durable-sleep.cs)
- [`ArmOrConsumeJobSleepTimer.sqlite.sql`](https://github.com/acta-dotnet/acta/blob/main/src/Acta/Operations/Execution/ArmOrConsumeJobSleepTimer/ArmOrConsumeJobSleepTimer.sqlite.sql)

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/200-durable-execution/205-durable-sleep/durable-sleep.cs)

Verified with every Acta release

`UseLocalDatabase` and `LearnLab` are helpers of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to read the outcome of a wait that can time out](/learn/311-call-outcome-timeout.md)
