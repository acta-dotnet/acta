// How to limit how many jobs run at once, and how often they start
// A `ConcurrencyKey` on the enqueue lets one job at a time run for that key. `ConcurrencyLimit` on the job gives a
// key several slots, and `RateLimit` meters how often attempts are admitted.
using Acta;
using Acta.Labs;
using Acta.Learn.ConcurrencyKey;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

[assembly: JobNamespace("concurrency-key")]

var builder = Host.CreateApplicationBuilder(args);
var lab = new LearnLab(builder.Configuration, args);

builder.Services.AddActa(j =>
{
    j.UseLocalDatabase(builder.Configuration);
    j.AddWorker<ConcurrencyKeyJobs>();
});

using var host = builder.Build();
await host.StartAsync();

var jobs = host.Services.GetRequiredService<IJobs>();

// learn: 1. Give jobs that must not overlap the same key
// Shared concurrency key serializes whole jobs: the key is taken after claim, before the handler; a worker claiming the second job while it's held releases back to Ready (no executor tied up). Contrast 207-run-with-lock, which serializes only a section while the waiter holds its executor.
var first = await jobs.EnqueueAsync(new RebuildIndex("acme"), o => o.ConcurrencyKey("rebuild:acme"));
var second = await jobs.EnqueueAsync(new RebuildIndex("acme"), o => o.ConcurrencyKey("rebuild:acme"));

// learn: end
Console.WriteLine("Enqueued two jobs with the same concurrency key.");

long ownerJobId;
long competitorJobId;
using var admissionTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
while (true)
{
    var firstStatus = (await jobs.GetAsync(first, admissionTimeout.Token))?.Status;
    var secondStatus = (await jobs.GetAsync(second, admissionTimeout.Token))?.Status;
    if (firstStatus == JobStatus.Executing && secondStatus == JobStatus.Ready)
    {
        ownerJobId = first.JobId;
        competitorJobId = second.JobId;
        break;
    }
    if (secondStatus == JobStatus.Executing && firstStatus == JobStatus.Ready)
    {
        ownerJobId = second.JobId;
        competitorJobId = first.JobId;
        break;
    }
    if (firstStatus?.IsFinished == true && secondStatus?.IsFinished == true)
    {
        throw new InvalidOperationException(
            "Both jobs finished before the admission boundary was observed; increase the lab handler delay."
        );
    }
    await Task.Delay(50, admissionTimeout.Token);
}
await lab.ShowAllAsync(
    "Explore both complete job records at the admission boundary",
    """
    SELECT *
    FROM jobs_view
    WHERE job_id IN (@ownerJobId, @competitorJobId)
    ORDER BY CASE WHEN job_id = @ownerJobId THEN 0 ELSE 1 END
    """,
    new { ownerJobId, competitorJobId }
);
await lab.ShowAsync(
    "One job executes; its competitor returns to Ready without holding a worker",
    """
    SELECT job_id, job_ref, job_status, concurrency_key, leased_by_worker_id, next_run_at_utc
    FROM jobs_view
    WHERE job_id IN (@ownerJobId, @competitorJobId)
    ORDER BY CASE WHEN job_id = @ownerJobId THEN 0 ELSE 1 END
    """,
    new { ownerJobId, competitorJobId }
);
await lab.ShowAsync(
    "The concurrency key is a named lock owned by the running job",
    """
    SELECT lock_kind_code, lock_key, slot, job_id, expires_at_utc, hold_token
    FROM {{schema}}.locks
    WHERE job_id = @ownerJobId
    """,
    new { ownerJobId }
);

// The same gate with a size: [Job(ConcurrencyLimit = 2)] gives the key two concurrency slots, so two of these
// four run together and the rest bounce. No enqueue key here, so the definition name is the key.
var shards = new List<JobHandle>();
for (var i = 0; i < 4; i++)
{
    shards.Add(await jobs.EnqueueAsync(new ReindexShard(i)));
}
Console.WriteLine("Enqueued four jobs against a definition limited to two at a time.");

// Wait for the slots to be taken; the rows below only exist while handlers hold them.
using var slotTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
while (await ExecutingShardCountAsync(jobs, shards, slotTimeout.Token) < 2)
{
    await Task.Delay(50, slotTimeout.Token);
}
await lab.ShowAsync(
    "A sized key is two lock rows, one per slot",
    """
    SELECT lock_key, slot, job_id, expires_at_utc
    FROM {{schema}}.locks
    WHERE lock_kind_code = 20 AND lock_key = 'reindex-shard'
    ORDER BY slot
    """
);

(await first.WaitAsync()).ThrowIfFailed();
(await second.WaitAsync()).ThrowIfFailed();
await lab.ShowAsync(
    "The event history explains the budget-neutral admission bounce",
    """
    SELECT entity_id AS job_id, event, details_text, execution_number
    FROM events_view
    WHERE entity = 'job' AND entity_id IN (@firstJobId, @secondJobId)
    ORDER BY event_id
    """,
    new { firstJobId = first.JobId, secondJobId = second.JobId }
);

foreach (var shard in shards)
{
    (await shard.WaitAsync()).ThrowIfFailed();
}
Console.WriteLine($"Most shards running at once: {ReindexShardJob.MostAtOnce}, under a limit of 2");
await lab.ShowAsync(
    "All four shards finish, two at a time",
    """
    SELECT job_id, definition_name, job_status, concurrency_key
    FROM jobs_view
    WHERE definition_name = 'reindex-shard'
    ORDER BY job_id
    """
);

// The third gate: how OFTEN, not how many. [Job(RateLimit = "5/s")] meters starts against the
// database clock, and a job that arrives early is booked the next free instant rather than retried.
var pings = new List<JobHandle>();
for (var i = 0; i < 12; i++)
{
    pings.Add(await jobs.EnqueueAsync(new PingEndpoint(i)));
}
Console.WriteLine("Enqueued twelve jobs against a definition limited to five a second.");

foreach (var ping in pings)
{
    (await ping.WaitAsync()).ThrowIfFailed();
}

// The meter is two row shapes in `locks`, never a counter table: one meter row holding the next free
// turn and the next allowed start, plus one turn row per job still waiting for its turn. Turn rows are
// usually gone by the time the backlog has drained, which is itself the point.
await lab.ShowAsync(
    "The rate meter is a meter row plus one turn row per waiting job",
    """
    SELECT lock_kind_code, slot, job_id, expires_at_utc, next_start_at_utc
    FROM {{schema}}.locks
    WHERE lock_kind_code IN (30, 40) AND lock_key = 'ping-endpoint'
    ORDER BY lock_kind_code, slot
    """
);
await lab.ShowAsync(
    "An early job a quarter second or more from its turn re-arms once, budget-neutral, at its reserved instant",
    """
    SELECT entity_id AS job_id, event, details_text, execution_number
    FROM events_view
    WHERE definition_name = 'ping-endpoint' AND event = 'job.rescheduled' AND details_text LIKE '%"reason":"rate-limited"%'
    ORDER BY event_id
    """
);
await host.StopAsync();

static async Task<int> ExecutingShardCountAsync(IJobs jobs, List<JobHandle> shards, CancellationToken ct)
{
    var executing = 0;
    foreach (var shard in shards)
    {
        if ((await jobs.GetAsync(shard, ct))?.Status == JobStatus.Executing)
        {
            executing++;
        }
    }
    return executing;
}

namespace Acta.Learn.ConcurrencyKey
{
    public sealed record RebuildIndex(string Tenant);

    public sealed record ReindexShard(int Shard);

    public sealed record PingEndpoint(int Sequence);

    public sealed class PingEndpointJob
    {
        // learn: 3. Limit how often jobs start
        // RateLimit is the other admission gate: five admissions a second across the namespace's workers, every
        // execution taking a turn, a retry included. It is metered on the definition name because no RateName was given. Like ConcurrencyLimit it is an
        // operator-overridable policy value on the definitions row.
        [Job("ping-endpoint", RateLimit = "5/s")]
        // learn: end
        public Task Handle(PingEndpoint input, CancellationToken ct)
        {
            Console.WriteLine($"ping {input.Sequence} at {DateTime.UtcNow:HH:mm:ss.fff}");
            return Task.CompletedTask;
        }
    }

    public sealed class ReindexShardJob
    {
        // learn: 2. Let several run at once, up to a limit
        // ConcurrencyLimit is a per-definition policy value, so an operator can raise or lower it on the
        // definitions row without a deploy. Two at a time, whatever the fleet size.
        [Job("reindex-shard", ConcurrencyLimit = 2)]
        // learn: end
        public async Task Handle(ReindexShard input, CancellationToken ct)
        {
            var running = Interlocked.Increment(ref _running);
            lock (Gate)
            {
                MostAtOnce = Math.Max(MostAtOnce, running);
            }

            try
            {
                Console.WriteLine($"shard {input.Shard} started");
                await Task.Delay(1000, ct);
                Console.WriteLine($"shard {input.Shard} finished");
            }
            finally
            {
                Interlocked.Decrement(ref _running);
            }
        }

        private static readonly Lock Gate = new();
        private static int _running;

        /// <summary>The most shards this process saw running at the same moment.</summary>
        public static int MostAtOnce { get; private set; }
    }

    public sealed class RebuildIndexJob
    {
        private static int _n;

        [Job("rebuild-index")]
        public async Task Handle(RebuildIndex input, CancellationToken ct)
        {
            var n = Interlocked.Increment(ref _n);
            Console.WriteLine($"[{input.Tenant}] rebuild #{n} started");
            await Task.Delay(3000, ct);
            Console.WriteLine($"[{input.Tenant}] rebuild #{n} finished");
        }
    }
}
