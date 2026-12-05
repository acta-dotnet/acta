# How to enqueue many independent jobs from a handler

A handler takes `IJobs` and enqueues many independent jobs, each with a stable idempotency key. Nothing links them to the handler's job and nothing waits for them (compare 212's `MapAsync`).

## 1. Enqueue each job with a key taken from what it is

The handler can be retried, and a replay runs the whole loop again. With a stable key the replay gets the existing job back instead of a second copy.

The lines that matter:

```csharp
for (var i = 1; i <= input.PhotoCount; i++)
{
    var photo = i;
    await jobs.EnqueueAsync(new MakeThumbnail(photo), o => o.IdempotencyKey($"thumbnail-{input.AlbumId}-{photo}"), ct);
}
```

In `fan-out.cs` (excerpt):

```csharp
// Inject IJobs to fan a big task out into many small durable jobs the worker drains in parallel.
//
// Every enqueued job carries an idempotency key derived from what it is, not from when it was created.
// This handler is retryable, and the fan-out happens before it completes: a crash mid-loop replays
// the whole loop, so without a stable key the album would grow a second copy of every thumbnail
// already enqueued. With one, the replay re-enqueues and Acta returns the existing job instead.
public sealed class MakeAlbumThumbnailsJob(IJobs jobs)
{
    [Job("make-album-thumbnails")]
    public async Task Handle(MakeAlbumThumbnails input, CancellationToken ct)
    {
        Console.WriteLine($"fanning out {input.PhotoCount} thumbnail jobs");
        for (var i = 1; i <= input.PhotoCount; i++)
        {
            var photo = i;
            await jobs.EnqueueAsync(new MakeThumbnail(photo), o => o.IdempotencyKey($"thumbnail-{input.AlbumId}-{photo}"), ct);
        }
    }
}
```

## 2. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/600-job-composition/601-fan-out
```

Its output must contain:

```text
fanning out 5 thumbnail jobs
made thumbnail for photo #1
made thumbnail for photo #2
made thumbnail for photo #3
made thumbnail for photo #4
made thumbnail for photo #5
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- The album job and the thumbnail jobs it enqueues are independent jobs, not a parent and its children: none waits for another, and each is stored under its own job name. The names in `[Job("make-album-thumbnails")]` and `[Job("make-thumbnail")]`, and the namespace in `[assembly: JobNamespace("fan-out")]`, are stored with every job. Treat them as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `MakeAlbumThumbnails` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `make-album-thumbnails-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](/learn/502-job-versions.md).

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/600-job-composition/601-fan-out/fan-out.cs)

Verified with every Acta release

`UseLocalDatabase` is a helper of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to chain jobs into a pipeline](/learn/602-chained-jobs.md)
