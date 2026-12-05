# How to chain jobs into a pipeline

Each stage is a job of its own that enqueues the next one, with an idempotency key so a replayed handoff starts no second pipeline.

## 1. Enqueue the next stage as the last act of this one

The enqueue happens before this stage completes, so a replay repeats it. The key, taken from the document, makes the repeat answer the existing job.

The lines that matter:

```csharp
await jobs.EnqueueAsync(new RenderPdf(input.FileName), o => o.IdempotencyKey($"render-{input.FileName}"), ct);
```

In `chained-jobs.cs` (excerpt):

```csharp
public sealed class IngestDocumentJob(IJobs jobs)
{
    [Job("ingest-document")]
    public async Task Handle(IngestDocument input, CancellationToken ct)
    {
        Console.WriteLine($"ingested {input.FileName}");
        await jobs.EnqueueAsync(new RenderPdf(input.FileName), o => o.IdempotencyKey($"render-{input.FileName}"), ct);
    }
}
```

## 2. Let the next stage hand on the same way

Every stage enqueues the one after it under a key of its own; the last stage enqueues nothing.

The lines that matter:

```csharp
await jobs.EnqueueAsync(new ArchiveFile(input.FileName), o => o.IdempotencyKey($"archive-{input.FileName}"), ct);
```

In `chained-jobs.cs` (excerpt):

```csharp
public sealed class RenderPdfJob(IJobs jobs)
{
    [Job("render-pdf")]
    public async Task Handle(RenderPdf input, CancellationToken ct)
    {
        Console.WriteLine($"rendered {input.FileName} -> PDF");
        await jobs.EnqueueAsync(new ArchiveFile(input.FileName), o => o.IdempotencyKey($"archive-{input.FileName}"), ct);
    }
}
```

## 3. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/600-job-composition/602-chained-jobs
```

Its output must contain:

```text
ingested report.md
rendered report.md -> PDF
archived report.md - pipeline done
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- The jobs of the chain are independent jobs, not a parent and its children: each hands over to the next and ends, and each is stored under its own job name. The names in `[Job("ingest-document")]`, `[Job("render-pdf")]` and `[Job("archive-file")]`, and the namespace in `[assembly: JobNamespace("chained-jobs")]`, are stored with every job. Treat them as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `IngestDocument` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `ingest-document-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](/learn/502-job-versions.md).

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/600-job-composition/602-chained-jobs/chained-jobs.cs)

Verified with every Acta release

`UseLocalDatabase` is a helper of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to limit how many times a job retries](/learn/016-max-attempts.md)
