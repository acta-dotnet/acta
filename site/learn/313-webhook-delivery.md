# How to deliver a webhook: retry while the receiver is down, stop when it refuses

A thrown exception is retried. `DoNotRetry<T>` names the exception that can never succeed, so a refusal ends the job at once and an outage keeps its retries.

## 1. Throw one exception for a refusal and another for an outage

A receiver that answers 4xx has read the request and said no: sending it again changes nothing. 408 and 429 are the two that ask for another try. Everything else, a 5xx or no answer at all, leaves as the `HttpRequestException` that `EnsureSuccessStatusCode` and `PostAsync` throw, and the job's five attempts cover it.

The lines that matter:

```csharp
[Job("deliver-webhook", MaxAttempts = 5, Backoff = "1s")]
public async Task Handle(DeliverWebhook hook, CancellationToken ct)
{
    using var response = await http.PostAsync(hook.Url, new StringContent(hook.Body), ct);
    if ((int)response.StatusCode is >= 400 and < 500 and not 408 and not 429)
    {
        throw new WebhookRefused($"{hook.Url} answered {(int)response.StatusCode}");
    }
    response.EnsureSuccessStatusCode();
    Console.WriteLine($"Delivered to {hook.Url}");
}
```

In `webhook-delivery.cs` (excerpt):

```csharp
public sealed class DeliverWebhookJob(HttpClient http)
{
    [Job("deliver-webhook", MaxAttempts = 5, Backoff = "1s")]
    public async Task Handle(DeliverWebhook hook, CancellationToken ct)
    {
        using var response = await http.PostAsync(hook.Url, new StringContent(hook.Body), ct);
        if ((int)response.StatusCode is >= 400 and < 500 and not 408 and not 429)
        {
            throw new WebhookRefused($"{hook.Url} answered {(int)response.StatusCode}");
        }
        response.EnsureSuccessStatusCode();
        Console.WriteLine($"Delivered to {hook.Url}");
    }
}
```

## 2. Name the exception that is never retried

Acta retries every exception it has no reason to call final: only the application knows that a type can never succeed. This line says it once, for every job in the app, and a type derived from `WebhookRefused` counts too.

The lines that matter:

```csharp
j.DoNotRetry<WebhookRefused>();
```

In `webhook-delivery.cs` (excerpt):

```csharp
var builder = Host.CreateApplicationBuilder(args);

builder.Services.UseActa(j =>
{
    j.UseLocalDatabase(builder.Configuration);
    j.DoNotRetry<WebhookRefused>();
    j.AddWorker<WebhookDeliveryJobs>();
});
builder.Services.AddSingleton(new HttpClient(new FakeReceiver()));

// Quiet the framework's failure logging; both jobs fail on purpose.
builder.Logging.AddFilter("Acta", LogLevel.Error);
```

## 3. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/300-failure-and-recovery/313-webhook-delivery
```

Its output must contain:

```text
shop.example: Succeeded on execution 3
old-shop.example: Failed on execution 1, never retried
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- The name in `[Job("deliver-webhook")]` and the namespace in `[assembly: JobNamespace("webhook-delivery")]` are stored with every job. Treat them as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- Every exception Acta has no reason to call final is retried, your own validation error included. `DoNotRetry<T>()` declares a type that is final, once, where the app is wired.
- A declared type, and every type derived from it, ends the job as Failed on the attempt that threw it. Only the thrown exception is matched, never one it wraps.
- Two cases are left to the retries all the same. An attempt whose token was already cancelled, by its timeout or a lost lease, can surface as any exception, so it is retried. And a scheduled job on `Permanent` delivery fails that one firing and goes back to `Idle`.
- `ctx.FailAsync` is the way to end one job from inside its handler for a reason no exception type carries.
- The exception's message is stored as the failure message and shown on the dashboard and in alerts, so keep secrets and personal data out of it.

## Check yourself

1. The handler catches the refusal and throws `new InvalidOperationException("delivery failed", refused)`. `DoNotRetry<WebhookRefused>()` is still declared. What does the job do?
   - a) It fails at once: the refusal is inside the exception
   - b) It is retried until its attempts run out
   - c) It succeeds, because the refusal was caught
   - Answer: b. Only the thrown exception is matched, never one it wraps, and `InvalidOperationException` is not declared.

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/300-failure-and-recovery/313-webhook-delivery/webhook-delivery.cs)

Verified with every Acta release

`UseLocalDatabase` is a helper of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to cancel a job from inside its handler](/learn/302-cancel-job.md)
