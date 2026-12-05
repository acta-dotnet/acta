# How to wake workers across processes with Redis

`UseRedisWakeup` announces each enqueue over Redis, so a worker in another process starts the job within milliseconds instead of at its next poll.

## 1. Turn the Redis wake-up on in every process

Redis pub/sub wake: an enqueue in any process wakes workers in every process. Redis is a latency accelerator, not a correctness dependency; if it's down, workers fall back to polling at their `SafetyPollInterval`. `redis` is a StackExchange.Redis configuration string such as "localhost:6379", and the call comes from the `Acta.Redis` package.

The lines that matter:

```csharp
j.UseRedisWakeup(redis);
```

In `redis-wakeup.cs` (excerpt):

```csharp
var redis = builder.Configuration.GetConnectionString("redis") ?? Environment.GetEnvironmentVariable("ACTA_TEST_REDIS") ?? "localhost:6379";

builder.Services.UseActa(j =>
{
    j.UseLocalDatabase(builder.Configuration);

    j.UseRedisWakeup(redis);

    // An enqueue needs no registration, so the "enqueue" process adds no worker and runs no claim loop.
    if (role != "enqueue")
    {
        j.AddWorker<RedisWakeupJobs>();

        // Poll once a minute on purpose: a millisecond start then proves it was the Redis wake, not the poll.
        j.ConfigureOptions(o => o.SafetyPollInterval = TimeSpan.FromSeconds(60));
    }
});
```

## 2. The job it acts on

`redis-wakeup.cs` (excerpt):

```csharp
public static class PingJob
{
    [Job("ping")]
    public static void Handle(Ping input) =>
        Console.WriteLine($"{DateTime.Now:HH:mm:ss.fff} woke and ran a ping enqueued at {input.EnqueuedAt}");
}
```

## 3. Run it

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/900-runtime-and-tuning/903-redis-wakeup
```

Proven by other suites. The release check does not run this program. Needs a Redis server and a second process that enqueues while this one waits; RedisWakeupTests and Verify's throughput-redis rate ladder prove the same behaviour.

## Remember

- Redis wakeup is optional. Polling the database is what makes pickup correct, and a wakeup only makes it sooner. Two Acta databases on one Redis take different `ChannelPrefix` values.
- The name in `[Job("ping")]` and the namespace in `[assembly: JobNamespace("redis-wakeup")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `Ping` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `ping-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](/learn/502-job-versions.md).

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/900-runtime-and-tuning/903-redis-wakeup/redis-wakeup.cs)

Verified with every Acta release

`UseLocalDatabase` is a helper of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to set how many jobs a worker runs at once](/learn/904-worker-tuning.md)
