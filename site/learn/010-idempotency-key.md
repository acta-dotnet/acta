# How to keep a repeated request from creating a second job

With an idempotency key, a second enqueue with the same key answers the job that is already there.

## 1. Give the enqueue a key that names the request

`IdempotencyKeyFor(businessKey)` on the raw builder stores the key with the job's name in front, so one business key used by two jobs never collides.

The lines that matter:

```csharp
var request = JobRequestBuilder
    .Create("idempotency-key", "send-welcome-email")
    .Json(new SendWelcomeEmail("sam@example.com", "Sam"))
    .IdempotencyKeyFor(businessKey)
    .Build();

var first = await jobs.EnqueueAsync(request, CancellationToken.None);
```

In `idempotency-key.cs` (excerpt):

```csharp
var jobs = host.Services.GetRequiredService<IJobs>();

var businessKey = $"welcome:{Guid.NewGuid():N}";
var finalKey = IdempotencyKey.ForDefinition("send-welcome-email", businessKey);

var request = JobRequestBuilder
    .Create("idempotency-key", "send-welcome-email")
    .Json(new SendWelcomeEmail("sam@example.com", "Sam"))
    .IdempotencyKeyFor(businessKey)
    .Build();

var first = await jobs.EnqueueAsync(request, CancellationToken.None);

var second = await jobs.EnqueueAsync(new SendWelcomeEmail("sam@example.com", "Sam"), o => o.IdempotencyKey(finalKey));
```

## 2. Repeat the enqueue and get the same job back

A typed enqueue stores its key exactly as given, so to meet the first job it passes the same composed key. Two typed enqueues need only pass the same string to `IdempotencyKey(...)`. `finalKey` is that composed key, `IdempotencyKey.ForDefinition("send-welcome-email", businessKey)`, so this second enqueue answers the first job, deduplicated.

The lines that matter:

```csharp
var second = await jobs.EnqueueAsync(new SendWelcomeEmail("sam@example.com", "Sam"), o => o.IdempotencyKey(finalKey));
```

In `idempotency-key.cs` (excerpt):

```csharp
var first = await jobs.EnqueueAsync(request, CancellationToken.None);

var second = await jobs.EnqueueAsync(new SendWelcomeEmail("sam@example.com", "Sam"), o => o.IdempotencyKey(finalKey));
```

## 3. The job it acts on

`idempotency-key.cs` (excerpt):

```csharp
public static class WelcomeJob
{
    [Job("send-welcome-email")]
    public static void Handle(SendWelcomeEmail input) => Console.WriteLine($"Sent welcome email to {input.Name} <{input.Email}>");
}
```

## 4. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/000-fundamentals/010-idempotency-key
```

Its output must contain:

```text
Same job - deduplicated.
Sent welcome email to Sam <sam@example.com>
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- `handle.Action` says which happened: `EnqueueJobAction.Deduplicated` when the key matched a job already there, `Inserted` when this enqueue created it.
- `JobRequestBuilder.IdempotencyKeyFor(businessKey)` stores the key as `<job-name>:<business-key>`. A typed enqueue stores its key exactly as given, so it composes the same text to meet such a job.
- The key prevents a second job row, not a second side effect. Execution stays at-least-once.
- Keys keep their case: `Order-1` and `order-1` are two keys, so lowercase an id yourself when its source ignores case.
- The name in `[Job("send-welcome-email")]` and the namespace in `[assembly: JobNamespace("idempotency-key")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `SendWelcomeEmail` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `send-welcome-email-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](/learn/502-job-versions.md).

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/000-fundamentals/010-idempotency-key/idempotency-key.cs)

Verified with every Acta release

`UseLocalDatabase` is a helper of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to allow one job per hour or per day](/learn/028-one-job-per-period.md)
