# How to keep calls to a partner API under its quota

`RateLimit` caps how often a job's attempts start. Two jobs that call the same partner share one meter through `RateName`, so the partner sees one paced stream of calls.

## 1. Give both jobs one meter

`RateLimit = "4/s"` lets four attempts start each second, a retry included. `RateName` names the meter: without it each job has a meter of its own, and the partner would see both rates added up. A job that arrives early is not failed and spends no retry; it is booked the next free turn.

The lines that matter:

```csharp
[Job("push-order", RateLimit = "4/s", RateName = "partner-api")]
public void Order(PushOrder push) => partner.Call();

[Job("push-refund", RateLimit = "4/s", RateName = "partner-api")]
public void Refund(PushRefund push) => partner.Call();
```

In `partner-api-quota.cs` (excerpt):

```csharp
public sealed class PartnerJobs(FakePartner partner)
{
    [Job("push-order", RateLimit = "4/s", RateName = "partner-api")]
    public void Order(PushOrder push) => partner.Call();

    [Job("push-refund", RateLimit = "4/s", RateName = "partner-api")]
    public void Refund(PushRefund push) => partner.Call();
}
```

## 2. Read the quota the way the partner counts it

The meter lets one second's worth of its rate start at once, then keeps to the rate: `4/s` can start up to eight in one second. This partner allows eight calls a second, so the jobs declare half of it.

The lines that matter:

```csharp
var calls = partner.Calls;
var seconds = (calls[^1] - calls[0]).TotalSeconds;
var most = calls.Max(from => calls.Count(at => at >= from && at < from + TimeSpan.FromSeconds(1)));
Console.WriteLine($"The partner saw {calls.Count} calls over {seconds:F1} seconds, at most {most} in any one second.");
```

In `partner-api-quota.cs` (excerpt):

```csharp
var calls = partner.Calls;
var seconds = (calls[^1] - calls[0]).TotalSeconds;
var most = calls.Max(from => calls.Count(at => at >= from && at < from + TimeSpan.FromSeconds(1)));
Console.WriteLine($"The partner saw {calls.Count} calls over {seconds:F1} seconds, at most {most} in any one second.");
Console.WriteLine($"Twenty calls were spread over more than three seconds: {calls.Count == 20 && seconds > 3}");

await host.StopAsync();
```

## 3. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/200-durable-execution/226-partner-api-quota
```

Its output must contain:

```text
Twenty calls were spread over more than three seconds: True
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- The names in `[Job("push-order")]` and `[Job("push-refund")]` and the namespace in `[assembly: JobNamespace("partner-api-quota")]` are stored with every job. Treat them as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `RateLimit` is `"N/s"`, `"N/m"` or `"N/h"`. It caps how often attempts start, a retry included; `ConcurrencyLimit` caps how many run at once, and a job passes both.
- `RateName` names the meter within the namespace; without it the meter is the job's own name. Jobs that share a meter must declare the same rate.
- A job that arrives early is booked the next free turn. It is not failed and spends no retry, so a backlog drains at the rate.
- The meter can start one second's worth of its rate on top: `10/s` up to 20 in one second, `600/m` up to 610 in a minute. A meter of one per second or slower can start one more than it declares: `60/m` up to 61. A hard cap per second needs half of it declared.

## Check yourself

1. The partner blocks an account that makes more than 10 calls in one second. What do the jobs declare?
   - a) `RateLimit = "10/s"`
   - b) `RateLimit = "5/s"`
   - c) `RateLimit = "20/s"`
   - Answer: b. A meter can start one second's worth of its rate at once and then keeps to the rate, so `5/s` starts at most ten in any one second. `10/s` could start twenty.

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/200-durable-execution/226-partner-api-quota/partner-api-quota.cs)

Verified with every Acta release

`UseLocalDatabase` is a helper of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to apply each customer's commands in order while other customers keep moving](/learn/223-lane-per-customer.md)
