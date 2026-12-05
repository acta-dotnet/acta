// How to list and page through jobs
// `jobs.ListAsync` lists jobs with filters, pages through them by cursor, and counts them, and `jobs.Ledger` answers
// the health counters an operator's screen opens with.
using Acta;
using Acta.Learn.OperatorQueries;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

[assembly: JobNamespace("operator-queries")]

var builder = Host.CreateApplicationBuilder(args);

builder.Services.UseActa(j =>
{
    j.UseLocalDatabase(builder.Configuration);
    j.AddWorker<OperatorQueriesJobs>();
});

using var host = builder.Build();
await host.StartAsync();

var jobs = host.Services.GetRequiredService<IJobs>();

// Enqueue several jobs so there is data to query against.
Console.WriteLine("Enqueuing jobs across two definitions...");
var o1 = await jobs.ScheduleAsync(new GenerateReport("q1"), TimeSpan.FromHours(1));
var o2 = await jobs.EnqueueAsync(new GenerateReport("q2"));
var o3 = await jobs.EnqueueAsync(new GenerateReport("q3"));
var n1 = await jobs.EnqueueAsync(new SendNotification("n1"));
var n2 = await jobs.EnqueueAsync(new SendNotification("n2"));

// Cancel one job so there is a status to filter on. It is due in an hour, so no worker takes it first.
await jobs.CancelAsync(o1);

await Task.WhenAll(o1.WaitAsync(), o2.WaitAsync(), o3.WaitAsync(), n1.WaitAsync(), n2.WaitAsync());

Console.WriteLine("=== ListAsync (namespace filter, page size 3) ===");

// learn: 1. List jobs with a filter
// ListAsync with a namespace filter: all jobs in this namespace, three to a page, with the total.
var page1 = await jobs.ListAsync(new ListJobsQuery(JobNamespace: "operator-queries", PageSize: 3, IncludeTotal: true));

// learn: end
Console.WriteLine($"Page 1: {page1.Items.Count} items, total={page1.TotalCount}, hasMore={page1.HasMore}");
foreach (var item in page1.Items)
    Console.WriteLine($"  {item.JobRef} [{item.JobName}] status={item.Status}");

// ListAsync with a status filter.
Console.WriteLine("=== ListAsync (status=Cancelled filter) ===");
var cancelled = await jobs.ListAsync(new ListJobsQuery(JobNamespace: "operator-queries", Status: JobStatusCode.Cancelled));
Console.WriteLine($"Cancelled jobs: {cancelled.Items.Count}");
foreach (var item in cancelled.Items)
    Console.WriteLine($"  {item.JobRef} [{item.JobName}] status={item.Status}");

// ListAsync keyset paging: fetch the second page via NextCursor.
Console.WriteLine("=== Keyset paging: second page via NextCursor ===");
if (page1.HasMore && page1.NextCursor is not null)
{
    // learn: 2. Fetch the next page by its cursor
    // The same query with the cursor the last page handed back.
    var page2 = await jobs.ListAsync(new ListJobsQuery(JobNamespace: "operator-queries", PageSize: 3, Cursor: page1.NextCursor));
    // learn: end
    Console.WriteLine($"Page 2: {page2.Items.Count} items, hasMore={page2.HasMore}");
    foreach (var item in page2.Items)
        Console.WriteLine($"  {item.JobRef} [{item.JobName}] status={item.Status}");
}
else
{
    Console.WriteLine("(All jobs fit on one page - NextCursor was null.)");
}

// IncludeTotal: total count across the filter.
Console.WriteLine("=== IncludeTotal: total across namespace ===");
var withTotal = await jobs.ListAsync(new ListJobsQuery(JobNamespace: "operator-queries", PageSize: 1, IncludeTotal: true));
Console.WriteLine($"TotalCount across namespace: {withTotal.TotalCount}");

Console.WriteLine("=== GetOverviewAsync (system-wide) ===");

// learn: 3. Read the health counters
// GetOverviewAsync: one-shot health counters for the whole system.
// Schedules, workers, and alerts are listed through `jobs.Schedules`, `jobs.Workers` and `jobs.Alerts`; the event
// timeline is how-to 404.
var overview = await jobs.Ledger.GetOverviewAsync(new GetOverviewQuery());

// learn: end
Console.WriteLine($"Ready={overview.ReadyCount} Executing={overview.ExecutingCount} Failed={overview.FailedCount}");
Console.WriteLine($"UnresolvedAlerts={overview.UnresolvedAlertCount} DeadWorkers={overview.DeadWorkerCount}");

await host.StopAsync();

namespace Acta.Learn.OperatorQueries
{
    public sealed record GenerateReport(string ReportId);

    public sealed record SendNotification(string NotificationId);

    public static class ReportJob
    {
        [Job("generate-report")]
        public static void Handle(GenerateReport input) => Console.WriteLine($"[{input.ReportId}] report generated");
    }

    public static class NotificationJob
    {
        [Job("send-notification")]
        public static void Handle(SendNotification input) => Console.WriteLine($"[{input.NotificationId}] notification sent");
    }
}
