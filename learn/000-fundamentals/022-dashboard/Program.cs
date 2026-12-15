// How to see your jobs in the dashboard
// `MapActa` serves the dashboard and its JSON API from your own app. Its controls are off until you turn them on.
using Acta;
using Acta.Dashboard;
using Acta.Labs;
using Acta.Learn.DashboardSample;

[assembly: JobNamespace("dashboard-sample")]

var builder = WebApplication.CreateBuilder(args);
var lab = new LearnLab(builder.Configuration, args);

builder.Services.AddActa(j =>
{
    j.UseLocalDatabase(builder.Configuration);
    j.AddWorker<DashboardSampleJobs>();
});

// The failed/retrying rows are intentional fixtures; preserve their evidence without startup stack-trace noise.
builder.Logging.AddFilter("Acta", LogLevel.Error);

var app = builder.Build();

// learn: Map the dashboard into your app
// `MapActa` adds the dashboard and its JSON API under the path you give. By default it answers local requests only,
// and its controls (pause, resume, cancel, restart) stay disabled until `EnableControls` is set.
var enableControls = builder.Configuration.GetValue<bool>("Acta:Dashboard:EnableControls");
app.MapActa("/acta", options => options.EnableControls = enableControls);

// learn: end

await app.StartAsync();

var jobs = app.Services.GetRequiredService<IJobs>();
var successful = await jobs.EnqueueAsync(new GreetVisitor("successful-visitor"));
var failed = await jobs.EnqueueAsync(new BrokenImport("broken.csv"));
var retrying = await jobs.EnqueueAsync(new RetryImport("upstream.csv"));
var waiting = await jobs.EnqueueAsync(new AwaitApproval("invoice-42"));
var parent = await jobs.EnqueueAsync(new BuildPreview("catalog-7"));

await Task.Delay(1500);
await lab.ShowAllAsync(
    "Explore the complete records behind the dashboard",
    """
    SELECT *
    FROM jobs_view
    WHERE job_id IN (@successful, @failed, @retrying, @waiting, @parent)
    ORDER BY job_id
    """,
    new
    {
        successful = successful.JobId,
        failed = failed.JobId,
        retrying = retrying.JobId,
        waiting = waiting.JobId,
        parent = parent.JobId,
    }
);
await lab.ShowAsync(
    "The dashboard reads the same varied durable states as the operator views",
    """
    SELECT job_ref, definition_name, job_status, parent_job_id, execution_number, failure_count
    FROM jobs_view
    WHERE job_id IN (@successful, @failed, @retrying, @waiting, @parent)
    ORDER BY job_id
    """,
    new
    {
        successful = successful.JobId,
        failed = failed.JobId,
        retrying = retrying.JobId,
        waiting = waiting.JobId,
        parent = parent.JobId,
    }
);

Console.WriteLine();
Console.WriteLine("Seeded success, failure, retry, signal, recurring, parent, and child states for inspection.");
Console.WriteLine($"Dashboard: {app.Urls.FirstOrDefault() ?? "http://localhost:5000"}/acta");
Console.WriteLine($"Dashboard controls: {(enableControls ? "ENABLED" : "DISABLED")}");
if (!enableControls)
{
    Console.WriteLine("Set Acta__Dashboard__EnableControls=true to enable local controls intentionally.");
}
Console.WriteLine("Press Ctrl+C to stop.");

await app.WaitForShutdownAsync();

namespace Acta.Learn.DashboardSample
{
    public sealed record GreetVisitor(string Name);

    public readonly record struct HeartbeatTick;

    public sealed record BrokenImport(string FileName);

    public sealed record RetryImport(string FileName);

    public sealed record AwaitApproval(string InvoiceId);

    public sealed record BuildPreview(string CatalogId);

    public sealed record RenderThumbnail(string CatalogId);

    public static class GreetVisitorJob
    {
        [Job("greet-visitor")]
        public static async Task<string> Handle(GreetVisitor input, CancellationToken ct)
        {
            await Task.Delay(200, ct);
            return $"Hello, {input.Name}!";
        }
    }

    public static class BrokenImportJob
    {
        [Job("broken-import", MaxAttempts = 1)]
        public static Task Handle(BrokenImport input) => throw new InvalidDataException($"{input.FileName}: invalid header");
    }

    public static class RetryImportJob
    {
        [Job("retry-import", MaxAttempts = 5, Backoff = "30s")]
        public static Task Handle(RetryImport input) => throw new IOException($"{input.FileName}: upstream unavailable");
    }

    public static class AwaitApprovalJob
    {
        [Job("await-approval")]
        public static async Task Handle(AwaitApproval input, JobContext ctx)
        {
            Console.WriteLine($"[{input.InvoiceId}] waiting for approval");
            await ctx.WaitSignalAsync("approval");
        }
    }

    public static class PreviewJob
    {
        [Job("build-preview")]
        public static async Task Handle(BuildPreview input, JobContext ctx)
        {
            (await ctx.CallChildAsync("thumbnail", new RenderThumbnail(input.CatalogId))).ThrowIfFailed();
        }

        [Job("render-thumbnail")]
        public static async Task Handle(RenderThumbnail input, CancellationToken ct)
        {
            await Task.Delay(4000, ct);
            Console.WriteLine($"[{input.CatalogId}] thumbnail rendered");
        }
    }

    public sealed class HeartbeatJob
    {
        [Job("heartbeat", ScheduledDelivery = ScheduledDelivery.Permanent, EventRecording = EventRecording.Audit)]
        [Schedule("every-15-seconds", "*/15 * * * * *")]
        public Task Handle(HeartbeatTick input) => Task.Delay(50);
    }
}
