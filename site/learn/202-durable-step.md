# How to keep finished work from repeating on a retry

A named step records its outcome, so a retry returns it instead of doing the work again.

## 1. Put the work in a named step

`RunStepAsync` gives the work a name and records its outcome under that name. On a later execution of the handler, a step with a recorded outcome returns it instead of running its body. In this controlled path the later failure happens after step success is durable, so execution two reuses that outcome. A process crash after the external request but before Acta records success could invoke a normal step body again.

The lines that matter:

```csharp
await ctx.RunStepAsync("start-freeze-cycle", async step =>
{
    await Task.Delay(50, ct);
    Console.WriteLine($"[{box.BoxId}] requesting START-FREEZE with stable idempotency key freeze:{box.BoxId}");
});
```

In `durable-step.cs` (excerpt):

```csharp
private static int _attempts;

// MaxAttempts = 2: first attempt fails, second succeeds; retry waits 2s.
[Job("freeze-box", MaxAttempts = 2, Backoff = "2s")]
public async Task Handle(FreezeBox box, JobContext ctx, CancellationToken ct)
{
    await ctx.RunStepAsync("start-freeze-cycle", async step =>
    {
        await Task.Delay(50, ct);
        Console.WriteLine($"[{box.BoxId}] requesting START-FREEZE with stable idempotency key freeze:{box.BoxId}");
    });

    if (Interlocked.Increment(ref _attempts) == 1)
    {
        Console.WriteLine($"[{box.BoxId}] thermostat hiccup - retrying...");
        throw new InvalidOperationException("simulated transient failure");
    }

    Console.WriteLine($"[{box.BoxId}] box frozen");
}
```

## 2. Fail once after the step, and watch the retry skip it

The first attempt fails here, after the step. The retry runs the handler from the top, and the step answers from its record without running its body.

The lines that matter:

```csharp
if (Interlocked.Increment(ref _attempts) == 1)
{
    Console.WriteLine($"[{box.BoxId}] thermostat hiccup - retrying...");
    throw new InvalidOperationException("simulated transient failure");
}
```

In `durable-step.cs` (excerpt):

```csharp
// MaxAttempts = 2: first attempt fails, second succeeds; retry waits 2s.
[Job("freeze-box", MaxAttempts = 2, Backoff = "2s")]
public async Task Handle(FreezeBox box, JobContext ctx, CancellationToken ct)
{
    await ctx.RunStepAsync("start-freeze-cycle", async step =>
    {
        await Task.Delay(50, ct);
        Console.WriteLine($"[{box.BoxId}] requesting START-FREEZE with stable idempotency key freeze:{box.BoxId}");
    });

    if (Interlocked.Increment(ref _attempts) == 1)
    {
        Console.WriteLine($"[{box.BoxId}] thermostat hiccup - retrying...");
        throw new InvalidOperationException("simulated transient failure");
    }

    Console.WriteLine($"[{box.BoxId}] box frozen");
}
```

## 3. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/200-durable-execution/202-durable-step
```

Its output must contain:

```text
[box-1] thermostat hiccup - retrying...
[box-1] box frozen
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- Only work inside a step is skipped. Every bare line between steps runs again each time the handler is entered.
- A step is recorded when it finishes. A crash after the outside call but before the record runs the body again, so give the outside system a stable key taken from the job, never from the attempt.
- When the outside system can be asked whether it saw the effect, give the step a check: [Ask the provider before repeating a step after a crash](/learn/224-check-step.md).
- When one more attempt would be worse than not knowing, such as capturing a payment, use an at-most-once step: [Refuse to repeat a side effect after a crash](/learn/220-at-most-once-step.md).
- `"start-freeze-cycle"` is the key to the step's stored result. Rename it and the step runs again for every box that already ran it.
- The name in `[Job("freeze-box")]` and the namespace in `[assembly: JobNamespace("durable-step")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `FreezeBox` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `freeze-box-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](/learn/502-job-versions.md).

## Check yourself

1. The job fails once after the step and is retried. How many times does `requesting START-FREEZE` print?
   - a) Once
   - b) Twice
   - c) Never
   - Answer: a. Execution two starts at the first line, reaches `RunStepAsync`, finds the recorded outcome, and returns it without calling the body.
2. You rename the step `"start-freeze-cycle"` and deploy. A box whose cycle already ran is retried. What happens?
   - a) The stored result is found under the old name
   - b) The step runs again, since the new name has no stored result
   - c) The job fails
   - Answer: b. Renaming migrates nothing: the name is the key to the stored result.

## The lab behind it: a recorded step outcome is reused on replay

This program is an Engineering Lab: beside the how-to it prints the rows that show what happened, and its notes weigh the design against the alternatives.

### The problem

A retry repeats a handler. If an earlier side effect succeeded, repeating it can double-charge, send
twice, or corrupt an external state machine.

### Common approaches

| Approach | Benefit | Cost |
| --- | --- | --- |
| Bare handler code | Minimal ceremony | Repeats on replay |
| Normal durable step | Replays a recorded success | A crash before recording success can repeat the body |
| External idempotency key | Usually the strongest answer | The external system must implement it |
| Step with a check | Asks the external system before repeating a started step | The external system must be able to answer, and can answer late |
| At-most-once step | Acta will not invoke an interrupted body again | The outcome can remain ambiguous |
| Reconciliation | Resolves ambiguity from external evidence | Requires a readable external state/API |

### Why this design

`RunStepAsync` gives a named operation a durable record. Once the outcome is recorded, later executions
return it instead of calling the body again. The built-in failure after the step proves that distinction.

### Trade-offs

A normal step closes the replay gap only after completion is durable. It cannot atomically commit an
external side effect and Acta's row. For the interrupted-at-most-once choice, continue with
[`220-at-most-once-step`](/learn/220-at-most-once-step.md) rather than mistaking this lab for exactly-once.

### Run the experiment

```bash
dotnet run --project learn/200-durable-execution/202-durable-step
```

The handler fails once after `start-freeze-cycle`; the job reaches execution two, while this controlled
failure-after-completion path invokes the body once and the step row stays `succeeded`. The stable
external idempotency key in the example is still necessary for the crash-before-recording window.

### Rows to inspect

Run with `--all-columns` to execute the visible `SELECT *` Explore query first. The default Notice
queries select the fields that prove the lesson, and the text below explains their meaning.

The lab prints `jobs_view`, `steps_view`, and `events_view`. The job row proves replay; the step row
proves reuse of a recorded outcome; the event rows explain why execution one re-armed.

### Break it

Move the simulated failure into the step body and compare the row. The step stays `pending`, the throw
fails the attempt, and the job's retry runs the body again under the job's `MaxAttempts`. Then use lab 220
to explore a process stopping after step start but before outcome recording.

### When not to use

Do not use a durable step to disguise a non-idempotent API when that API offers a real idempotency key.
Prefer the external guarantee. Do not create a step for pure, cheap computation unless replay cost or
determinism makes the stored result worthwhile.

### Source trail

- [The related Engineering Lab](https://github.com/acta-dotnet/acta/blob/main/docs/engineering-labs.md)
- [`durable-step.cs`](https://github.com/acta-dotnet/acta/blob/main/learn/200-durable-execution/202-durable-step/durable-step.cs)
- [`RuntimeJobContext.cs`](https://github.com/acta-dotnet/acta/blob/main/src/Acta/Engine/Worker/Context/RuntimeJobContext.cs)
- [`StepAtMostOnceSpec.cs`](https://github.com/acta-dotnet/acta/blob/main/tests/Acta.Tests.Conformance/Scenarios/StepAtMostOnceSpec.cs)

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/200-durable-execution/202-durable-step/durable-step.cs)

Verified with every Acta release

`UseLocalDatabase` and `LearnLab` are helpers of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to keep a value across retries](/learn/203-durable-variable.md)
