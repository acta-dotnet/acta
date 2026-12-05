// How to fix a failed job's input and run it again
// A job that failed on bad input is not lost and need not be enqueued again: `UpdateInputAsync` corrects what it
// stored, and `RestartAsync` runs the same job with it. The steps that had succeeded are not run again.
using Acta;
using Acta.Learn.FixInputAndRestart;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

[assembly: JobNamespace("fix-input-and-restart")]

var builder = Host.CreateApplicationBuilder(args);

var renderer = new FakePdfRenderer();
builder.Services.AddSingleton(renderer);
builder.Services.UseActa(j =>
{
    j.UseLocalDatabase(builder.Configuration);
    j.AddWorker<FixInputAndRestartJobs>();
});

// Quiet the framework's failure logging; the job fails on purpose.
builder.Logging.AddFilter("Acta", LogLevel.Error);

using var host = builder.Build();
await host.StartAsync();

var jobs = host.Services.GetRequiredService<IJobs>();

// The address has a typo, a comma for the dot. The invoice is rendered, and the job then fails for good.
var failed = await jobs.EnqueueAsync(new SendInvoice("o-17", "ana@example,com"));
var first = await failed.WaitAsync();
Console.WriteLine($"First run: {first.Status}, the PDF was rendered {renderer.Rendered} time");

// learn: Correct the input, then restart the job
// The job is the same job: its ref, its history and its recorded steps stay. `UpdateInputAsync` replaces the
// input it stored, and `RestartAsync` makes it ready to run again with a fresh budget of attempts. Both reasons
// are written to its history.
await jobs.UpdateInputAsync(failed, JobPayload.Json(new SendInvoice("o-17", "ana@example.com")), reasonMessage: "typo in the address");
await jobs.RestartAsync(failed, reasonMessage: "address corrected");

// learn: end
var second = await failed.WaitAsync();
var job = await jobs.GetAsync(failed);
Console.WriteLine($"Second run: {second.Status} on execution {job!.ExecutionNumber} of the same job: {job.JobRef == failed.JobRef}");
Console.WriteLine($"The PDF was rendered {renderer.Rendered} time in all");

await host.StopAsync();

namespace Acta.Learn.FixInputAndRestart
{
    public sealed record SendInvoice(string OrderId, string Email);

    public sealed class SendInvoiceJob(FakePdfRenderer renderer)
    {
        [Job("send-invoice")]
        public async Task Handle(SendInvoice invoice, JobContext ctx)
        {
            var pdf = await ctx.RunStepAsync("render-pdf", step => renderer.RenderAsync(invoice.OrderId));

            if (!invoice.Email.Contains('.', StringComparison.Ordinal))
            {
                await ctx.FailAsync($"{invoice.Email} is not an address");
            }

            Console.WriteLine($"Sent {pdf} to {invoice.Email}");
        }
    }

    /// <summary>Stands in for the PDF renderer, and counts how often it was asked.</summary>
    public sealed class FakePdfRenderer
    {
        private int _rendered;

        public int Rendered => _rendered;

        public Task<string> RenderAsync(string orderId)
        {
            Interlocked.Increment(ref _rendered);
            return Task.FromResult($"invoice-{orderId}.pdf");
        }
    }
}
