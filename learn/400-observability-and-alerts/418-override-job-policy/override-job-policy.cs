// How to change a job's retry settings without a deploy
// What `[Job(...)]` declares is the default. `jobs.Definitions` reads the settings a job runs under and overrides
// one of them in the database, and the running workers take the change with no restart.
using System.Collections.Concurrent;
using Acta;
using Acta.Learn.OverrideJobPolicy;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

[assembly: JobNamespace("override-job-policy")]

var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddSingleton<FakePartner>();
builder.Services.AddActa(j =>
{
    j.UseLocalDatabase(builder.Configuration);

    // A worker reads overrides on its heartbeat, every 45 seconds unless set. One second keeps this run short.
    j.ConfigureOptions(o => o.Advanced.HeartbeatInterval = TimeSpan.FromSeconds(1));
    j.AddWorker<OverrideJobPolicyJobs>();
});

// Quiet the framework's failure logging; the partner fails on purpose.
builder.Logging.AddFilter("Acta", LogLevel.Error);

using var host = builder.Build();
await host.StartAsync();

var jobs = host.Services.GetRequiredService<IJobs>();

// The partner refuses the first three calls for a warehouse, and the code allows two attempts.
var before = await jobs.EnqueueAsync(new SyncInventory("warehouse-a"));
var failed = await before.WaitAsync();
Console.WriteLine($"Before: {failed.Status} after {(await jobs.GetAsync(before))!.ExecutionNumber} executions");

// learn: 1. Read the settings the job runs under
// A definition is a job's settings as the database holds them: what the code declared, what an operator
// overrode, and the value in effect. Its version guards the edit below against someone else's.
var definition = await jobs.Definitions.GetAsync("override-job-policy", "sync-inventory");

// learn: end

// learn: 2. Override one setting
// The override set replaces the one before it, so this call leaves `MaxAttempts` overridden and nothing else.
// The reason is stored with the event the change writes.
var changed = await jobs.Definitions.UpdateOverridesAsync(
    "override-job-policy",
    "sync-inventory",
    definition!.Version,
    new DefinitionPolicyOverrides(MaxAttempts: 5),
    reasonMessage: "the partner is flaky this week"
);

// learn: end
definition = await jobs.Definitions.GetAsync("override-job-policy", "sync-inventory");
Console.WriteLine($"MaxAttempts {definition!.MaxAttempts} in the code, {definition.MaxAttemptsEffective} in effect ({changed.Action})");

// A worker reads overrides on its heartbeat. Once this app's worker has beaten twice since the change, the first of
// those beats has read it.
var beats = new HashSet<DateTime>();
var beatsBefore = -1;
while (beatsBefore < 0 || beats.Count < beatsBefore + 2)
{
    var workers = await jobs.Workers.ListAsync(new ListWorkersQuery("override-job-policy", WorkerStatus.Active));
    beats.UnionWith(workers.Items.Select(worker => worker.LastSeenAtUtc));
    beatsBefore = beatsBefore < 0 ? beats.Count : beatsBefore;
    await Task.Delay(200);
}

var after = await jobs.EnqueueAsync(new SyncInventory("warehouse-b"));
var succeeded = await after.WaitAsync();
Console.WriteLine($"After: {succeeded.Status} on execution {(await jobs.GetAsync(after))!.ExecutionNumber}");

// learn: 3. Take the override back
// An empty set clears every override, and the job runs under the code's values again.
await jobs.Definitions.UpdateOverridesAsync(
    "override-job-policy",
    "sync-inventory",
    definition.Version,
    new DefinitionPolicyOverrides(),
    reasonMessage: "the partner is stable again"
);

// learn: end
definition = await jobs.Definitions.GetAsync("override-job-policy", "sync-inventory");
Console.WriteLine($"Cleared: MaxAttempts {definition!.MaxAttemptsEffective} in effect");

await host.StopAsync();

namespace Acta.Learn.OverrideJobPolicy
{
    public sealed record SyncInventory(string Warehouse);

    public sealed class SyncInventoryJob(FakePartner partner)
    {
        [Job("sync-inventory", MaxAttempts = 2, Backoff = "0s")]
        public Task Handle(SyncInventory sync, CancellationToken ct)
        {
            partner.Send(sync.Warehouse);
            return Task.CompletedTask;
        }
    }

    /// <summary>Stands in for a partner that refuses the first three calls it gets for each warehouse.</summary>
    public sealed class FakePartner
    {
        private readonly ConcurrentDictionary<string, int> _calls = new();

        public void Send(string warehouse)
        {
            if (_calls.AddOrUpdate(warehouse, 1, (_, calls) => calls + 1) <= 3)
            {
                throw new HttpRequestException("the partner answered 503");
            }
        }
    }
}
