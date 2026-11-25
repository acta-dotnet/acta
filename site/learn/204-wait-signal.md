# How to wait for an approval without holding a worker

A job parks on a named signal, holds no worker, and carries on when the signal is raised.

## 1. Wait for a named signal in the handler

`WaitSignalAsync` stores the wait as a row and ends this execution. The job reads `suspended`. Suspends (no executor held) until the named signal is raised, then re-enters with the latched payload.

The lines that matter:

```csharp
var decision = await context.WaitSignalAsync<Decision>("approval", ct);
```

In `wait-signal.cs` (excerpt):

```csharp
public sealed class ApproveExpenseJob
{
    [Job("approve-expense")]
    public async Task Handle(ApproveExpense expense, JobContext context, CancellationToken ct)
    {
        var decision = await context.WaitSignalAsync<Decision>("approval", ct);
        var amount = expense.Amount.ToString("0.00", CultureInfo.InvariantCulture);
        Console.WriteLine($"[{expense.Id}] expense for {amount} EUR {(decision!.Approved ? "APPROVED" : "rejected")} by {decision.By}");
    }
}
```

## 2. Raise the signal when the answer arrives

Whoever learns the answer raises the signal by name on that job: an endpoint, another job, an operator. The value is stored, the job becomes ready, and the handler runs again from its first line. This time the wait returns the stored value.

The lines that matter:

```csharp
await jobs.RaiseSignalAsync(job, "approval", new Decision(true, "alice"));
```

In `wait-signal.cs` (excerpt):

```csharp
await jobs.RaiseSignalAsync(job, "approval", new Decision(true, "alice"));
Console.WriteLine("approved - the job resumes.");
var terminal = await WaitForAsync(jobs, job.JobRef, static snapshot => snapshot.Status.IsFinished, "signal-waiting job to finish");
EnsureDone(terminal);
await ShowSignalStateAsync(lab, job.JobId);
await host.StopAsync();
```

## 3. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/200-durable-execution/204-wait-signal
```

Its output must contain:

```text
Brief/non-interactive run: raising the approval signal automatically.
approved - the job resumes.
[exp-1] expense for 4200.00 EUR APPROVED by alice
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- A `suspended` job is healthy. It is waiting, not stuck.
- The handler starts from the top when the signal arrives. Put work that must not repeat in a step.
- Decide what happens if nobody answers: `WaitSignalAsync<Decision>("approval", TimeSpan.FromDays(14), ct)` returns an outcome whose `TimedOut` is true when the deadline passed.
- A raise proves nothing about who sent it. Check the caller in your endpoint before you raise.
- A raise that comes before the handler reaches its wait is stored, and the wait reads it without parking.
- The typed value is null when the signal was raised without one. A value binds leniently, so give an enum a first value that grants nothing.
- A signal keeps the value of its first raise. Keep timestamps and per-attempt ids out of it, so a repeated raise answers `AlreadyInState`.
- `"approval"` names the signal an expense waits on, and the approver raises it by that name. A renamed signal is a different signal, so let the waiting expenses finish before you rename it.
- A job that waits for a signal or a timer can stay stored for days. The name in `[Job("approve-expense")]` is stored with every job. Treat it as permanent once jobs exist under it: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `ApproveExpense` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `approve-expense-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](/learn/502-job-versions.md).

## Check yourself

1. While the job waits for the signal, which worker holds it?
   - a) The worker that started it
   - b) Whichever worker is idle
   - c) No worker
   - Answer: c. The wait is a row. The job reads `suspended` with no worker and no lease, so the process can stop and the wait is still there.
2. The signal is raised. On which execution does the job finish?
   - a) Execution 1 carries on where it stopped
   - b) Execution 2, from the first line of the handler
   - c) A new job is created
   - Answer: b. Acta does not resume in the middle of a method. It runs the handler again, and the wait answers from its stored value.
3. You rename the signal `"approval"` while expenses are waiting. What is the new name to those jobs?
   - a) The same signal under a new label
   - b) A different signal
   - c) An error at startup
   - Answer: b. The name is the key to what the job has stored, so let the waiting jobs finish before you rename it.

## The lab behind it: waiting is a row, not a worker

This program is an Engineering Lab: beside the how-to it prints the rows that show what happened, and its notes weigh the design against the alternatives.

### The problem

A job may wait hours or days for a person or another system. Keeping a task alive consumes capacity and
still loses the continuation when the process stops.

### Common approaches

- Block a task and hold process-local state.
- Poll until the external condition becomes true.
- Self-reschedule when the job can check readiness itself.
- Latch an explicit signal when another actor knows the event happened.
- Delegate a large externally orchestrated process to a workflow engine.

### Why this design

`WaitSignalAsync` writes a named checkpoint and ends the execution. The worker lease is cleared. Raising
the signal stores its payload and re-arms the same job; the handler re-enters and reads the latch, which stays set for any later replay.

### Trade-offs

The handler starts from the top on execution two. Only durable steps and checkpoints suppress repeated
work. Signals also require a reliable actor to raise the correct named latch and a policy for signals
that never arrive.

### Run the experiment

```bash
dotnet run --project learn/200-durable-execution/204-wait-signal
```

Press `S` when prompted. Use `--brief` for an automatic non-interactive run.

### Rows to inspect

Run with `--all-columns` to execute the visible `SELECT *` Explore query first. The default Notice
queries select the fields that prove the lesson, and the text below explains their meaning.

Before the signal, `jobs_view` shows `suspended` with null worker/lease columns and
`checkpoints_view` shows a pending signal. After the raise, the checkpoint contains the latched value
and the same job finishes on execution two.

### Break it

Run a real two-process recovery against one configured database:

```bash
dotnet run --project learn/200-durable-execution/204-wait-signal -- start
dotnet run --project learn/200-durable-execution/204-wait-signal -- inspect <printed-job-ref>
dotnet run --project learn/200-durable-execution/204-wait-signal -- raise <printed-job-ref>
```

`start` stops after suspension. `inspect` starts no worker and proves that the exact identity remains
suspended and unleased. `raise` does not enqueue another job; it signals that identity and waits for its
second execution to finish.

### When not to use

Use rescheduling instead when the job owns the readiness check. Use polling when the source cannot emit
a signal and the load is acceptable. Prefer a workflow product for very large, externally authored,
human-centric processes.

### Source trail

- [The related Engineering Lab](https://github.com/acta-dotnet/acta/blob/main/docs/engineering-labs.md)
- [`wait-signal.cs`](https://github.com/acta-dotnet/acta/blob/main/learn/200-durable-execution/204-wait-signal/wait-signal.cs)
- [`RuntimeJobContext.cs`](https://github.com/acta-dotnet/acta/blob/main/src/Acta/Engine/Worker/Context/RuntimeJobContext.cs)
- [`WaitJobSignal.sqlite.sql`](https://github.com/acta-dotnet/acta/blob/main/src/Acta/Operations/Signals/WaitJobSignal/WaitJobSignal.sqlite.sql)

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/200-durable-execution/204-wait-signal/wait-signal.cs)

Verified with every Acta release

`UseLocalDatabase` and `LearnLab` are helpers of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to hold a sign-up until the email is confirmed](/learn/221-pending-signup.md)
