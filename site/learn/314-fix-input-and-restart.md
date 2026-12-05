# How to fix a failed job's input and run it again

A job that failed on bad input is not lost and need not be enqueued again: `UpdateInputAsync` corrects what it stored, and `RestartAsync` runs the same job with it. The steps that had succeeded are not run again.

## 1. Correct the input, then restart the job

The job is the same job: its ref, its history and its recorded steps stay. `UpdateInputAsync` replaces the input it stored, and `RestartAsync` makes it ready to run again with a fresh budget of attempts. Both reasons are written to its history.

The lines that matter:

```csharp
await jobs.UpdateInputAsync(failed, JobPayload.Json(new SendInvoice("o-17", "ana@example.com")), reasonMessage: "typo in the address");
await jobs.RestartAsync(failed, reasonMessage: "address corrected");
```

In `fix-input-and-restart.cs` (excerpt):

```csharp
// The address has a typo, a comma for the dot. The invoice is rendered, and the job then fails for good.
var failed = await jobs.EnqueueAsync(new SendInvoice("o-17", "ana@example,com"));
var first = await failed.WaitAsync();
Console.WriteLine($"First run: {first.Status}, the PDF was rendered {renderer.Rendered} time");

await jobs.UpdateInputAsync(failed, JobPayload.Json(new SendInvoice("o-17", "ana@example.com")), reasonMessage: "typo in the address");
await jobs.RestartAsync(failed, reasonMessage: "address corrected");
var second = await failed.WaitAsync();
var job = await jobs.GetAsync(failed);
Console.WriteLine($"Second run: {second.Status} on execution {job!.ExecutionNumber} of the same job: {job.JobRef == failed.JobRef}");
Console.WriteLine($"The PDF was rendered {renderer.Rendered} time in all");

await host.StopAsync();
```

## 2. The job it acts on

`fix-input-and-restart.cs` (excerpt):

```csharp
public sealed class SendInvoiceJob(FakePdfRenderer renderer)
{
    [Job("send-invoice")]
    public async Task Handle(SendInvoice invoice, JobContext ctx)
    {
        var pdf = await ctx.RunStepAsync("render-pdf", step => renderer.RenderAsync(invoice.OrderId));

        if (!invoice.Email.Contains('.', StringComparison.Ordinal))
        {
            await ctx.FailAsync($"{invoice.Email} is not an address");
        }

        Console.WriteLine($"Sent {pdf} to {invoice.Email}");
    }
}
```

## 3. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/300-failure-and-recovery/314-fix-input-and-restart
```

Its output must contain:

```text
First run: Failed, the PDF was rendered 1 time
Second run: Succeeded on execution 2 of the same job: True
The PDF was rendered 1 time in all
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- A restart keeps every step that succeeded. `"render-pdf"` is the key to that step's stored result, so the second run reads the PDF it made and does not render again.
- A kept step returns what it computed from the old input. When the correction changes what a finished step should have produced, restart is the wrong tool: enqueue a new job.
- The input of a job that stored one can be changed in every state but while it is running, because a worker may already have read it. The answer's `Action` says whether the change was applied.
- A restart is the same job: the same ref, the same history with the failure in it, and a fresh budget of attempts.
- `UpdateInputAsync` and `RestartAsync` each take a reason, and each writes an event, so the history says what changed and why. It says who as well when the calls go through `jobs.As("ana")`.
- The name in `[Job("send-invoice")]` and the namespace in `[assembly: JobNamespace("fix-input-and-restart")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `SendInvoice` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `send-invoice-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](/learn/502-job-versions.md).

## Check yourself

1. The job rendered its PDF in a step, then failed on a bad address. The address is corrected and the job restarted. How often is the PDF rendered in all?
   - a) Twice: a restart runs the handler from its first line
   - b) Once: the step that succeeded is not run again
   - c) Never again, and the second run has no PDF
   - Answer: b. The handler does run from its first line, and the step answers from its stored result.

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/300-failure-and-recovery/314-fix-input-and-restart/fix-input-and-restart.cs)

Verified with every Acta release

`UseLocalDatabase` is a helper of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to change a job's retry settings without a deploy](/learn/418-override-job-policy.md)
