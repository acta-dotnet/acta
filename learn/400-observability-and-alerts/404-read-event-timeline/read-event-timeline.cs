// How to read why a job did what it did
// The append-only event history answers why a job did what it did. `ListEventsAsync` reads one job's timeline, and
// `ListJobsQuery` with `Parent` finds the children whose timelines belong beside it.
using Acta;
using Acta.Learn.ReadEventTimeline;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

[assembly: JobNamespace("read-event-timeline")]

var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddActa(j =>
{
    j.UseLocalDatabase(builder.Configuration);
    j.AddWorker<ReadEventTimelineJobs>();
});

using var host = builder.Build();
await host.StartAsync();

var jobs = host.Services.GetRequiredService<IJobs>();

// Enqueue the parent; it will start a child that deliberately fails.
Console.WriteLine("enqueuing parent job...");
var parent = await jobs.EnqueueAsync(new RunReport("q4-2024"));

// Wait for the lineage to reach a terminal state.
Console.WriteLine("waiting for lineage to finish...");
var finished = await parent.WaitAsync();

Console.WriteLine($"parent finished with status: {finished.Status}");

Console.WriteLine("event timeline for the lineage:");

// learn: Read the timeline of the job and its children
// A timeline is one job's, so read the parent's and then each child's. The parent starts a `collect` child that
// fails with "data origin unavailable", which is the reason the child's timeline shows.
// Events are returned newest-first; reverse to print in chronological order.
var children = await jobs.ListAsync(new ListJobsQuery(Parent: parent));
var events = new List<ListEventsItem>();
foreach (var job in children.Items.Select(child => child.JobRef).Prepend(parent.JobRef))
{
    var page = await jobs.Ledger.ListEventsAsync(new ListEventsQuery(Job: job, PageSize: 100));
    events.AddRange(page.Items.Reverse());
}

// learn: end
foreach (var e in events)
{
    var details = e.DetailsText is { } d ? $" {d}" : "";
    var msg = e.Message is { } m ? $" ({m})" : "";
    Console.WriteLine($"  [{e.JobRef}] {e.EventCode}{details}{msg}");
}

await host.StopAsync();

namespace Acta.Learn.ReadEventTimeline
{
    public sealed record RunReport(string Period);

    public sealed record CollectData(string Period);

    public static class ReportingJobs
    {
        // Parent starts a child that gathers data; the child fails deliberately to show a failure reason on the timeline.
        [Job("run-report", MaxAttempts = 1)]
        public static async Task HandleParent(RunReport input, JobContext ctx)
        {
            Console.WriteLine($"[run-report] starting data collection for {input.Period}");
            var collected = await ctx.CallChildAsync("collect", new CollectData(input.Period));
            if (!collected.Succeeded)
            {
                await ctx.FailAsync($"data collection failed for {input.Period}");
            }
        }

        [Job("collect-data", MaxAttempts = 1)]
        public static Task HandleChild(CollectData input, JobContext ctx)
        {
            Console.WriteLine($"[collect-data] data origin unavailable for {input.Period}");
            return ctx.FailAsync("data origin unavailable");
        }
    }
}
