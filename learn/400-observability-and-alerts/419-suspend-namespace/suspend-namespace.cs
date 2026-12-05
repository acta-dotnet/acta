// How to hold new work out of a namespace during an incident
// Suspending a namespace refuses every new job for it and holds its schedules. The jobs it already holds still
// run, and a resume lets work in again.
using Acta;
using Acta.Learn.SuspendNamespace;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

[assembly: JobNamespace("suspend-namespace")]

var builder = Host.CreateApplicationBuilder(args);

builder.Services.UseActa(j =>
{
    j.UseLocalDatabase(builder.Configuration);
    j.AddWorker<SuspendNamespaceJobs>();
});

using var host = builder.Build();
await host.StartAsync();

var jobs = host.Services.GetRequiredService<IJobs>();

// A run that was stopped half-way leaves the namespace suspended in the local database. Resuming a namespace that
// is active changes nothing.
await jobs.Namespaces.ResumeAsync("suspend-namespace", reasonMessage: "start of the run");

// This job is enqueued before the suspend and is due two seconds later, when the namespace is suspended.
var held = await jobs.ScheduleAsync(new ChargeCard("o-17"), TimeSpan.FromSeconds(2));

// learn: 1. Suspend the namespace, with a reason
// From here on no new job is let in. The reason is stored with the event the suspend writes.
await jobs.Namespaces.SuspendAsync("suspend-namespace", reasonMessage: "incident 1042");

// learn: end
var whenSuspended = (await jobs.GetAsync(held))!.Status;
Console.WriteLine($"Enqueued before the suspend, {whenSuspended} when it began, run during it: {(await held.WaitAsync()).Status}");

// learn: 2. A new job is refused, and says why
// The enqueue throws and stores nothing, so the caller knows at once and can answer its own caller.
try
{
    await jobs.EnqueueAsync(new ChargeCard("o-18"));
}
catch (EnqueueRejectedException refused)
{
    Console.WriteLine($"Refused: {refused.Reason}");
}

// learn: end

// learn: 3. Let work in again
// A resume lets enqueues in again and frees the namespace's schedules; each schedule's `MisfireStrategy` decides
// what becomes of the time it missed. The reason is stored with the event the resume writes.
await jobs.Namespaces.ResumeAsync("suspend-namespace", reasonMessage: "incident closed");

// learn: end
var after = await jobs.EnqueueAsync(new ChargeCard("o-18"));
Console.WriteLine($"Enqueued after the resume: {(await after.WaitAsync()).Status}");

await host.StopAsync();

namespace Acta.Learn.SuspendNamespace
{
    public sealed record ChargeCard(string OrderId);

    public static class ChargeCardJob
    {
        [Job("charge-card")]
        public static void Handle(ChargeCard charge) { }
    }
}
