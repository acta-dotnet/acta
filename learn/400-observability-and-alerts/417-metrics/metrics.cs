// How to read Acta's metrics
// Acta counts what its workers do on one .NET meter, `Acta`. This program listens to it directly and prints two
// instruments; an app sends the same meter to its monitoring through OpenTelemetry.
using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Acta;
using Acta.Learn.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

[assembly: JobNamespace("metrics")]

var executions = new ConcurrentDictionary<string, long>();
var durations = new ConcurrentBag<double>();

// learn: 1. Listen to the meter named Acta
// Every instrument Acta publishes is on this one meter. With OpenTelemetry the line is `metrics.AddMeter("Acta")`
// inside `AddOpenTelemetry().WithMetrics(...)`, and the exporter you chose does the rest. A `MeterListener` reads
// the same measurements with no package at all.
using var listener = new MeterListener();
listener.InstrumentPublished = (instrument, meter) =>
{
    if (instrument.Meter.Name == "Acta")
    {
        meter.EnableMeasurementEvents(instrument);
    }
};

// learn: end

// learn: 2. Read an instrument and its tags
// `acta.executions` counts finished executions, and its `outcome` tag says how each ended. It also carries
// `namespace` and `job_name`, so a dashboard can split it by job. `acta.executions.duration` is how long each
// handler ran, in milliseconds. Acta's own jobs in the namespace, such as the alert pass, report on the same
// instruments, so this program keeps the measurements of its own job.
listener.SetMeasurementEventCallback<long>(
    (instrument, count, tags, _) =>
    {
        if (instrument.Name == "acta.executions" && Tag(tags, "job_name") == "resize-image")
        {
            executions.AddOrUpdate(Tag(tags, "outcome")!, count, (_, total) => total + count);
        }
    }
);
listener.SetMeasurementEventCallback<double>(
    (instrument, milliseconds, tags, _) =>
    {
        if (instrument.Name == "acta.executions.duration" && Tag(tags, "job_name") == "resize-image")
        {
            durations.Add(milliseconds);
        }
    }
);
listener.Start();

static string? Tag(ReadOnlySpan<KeyValuePair<string, object?>> tags, string name)
{
    foreach (var tag in tags)
    {
        if (tag.Key == name)
        {
            return tag.Value as string;
        }
    }

    return null;
}

// learn: end

var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddActa(j =>
{
    j.UseLocalDatabase(builder.Configuration);
    j.AddWorker<MetricsJobs>();
});

// Quiet the framework's failure logging; one execution fails on purpose.
builder.Logging.AddFilter("Acta", LogLevel.Error);

using var host = builder.Build();
await host.StartAsync();

var jobs = host.Services.GetRequiredService<IJobs>();

// Four images; the third fails on its first execution and succeeds on its second.
foreach (var image in new[] { "a.png", "b.png", "broken-once.png", "d.png" })
{
    (await jobs.CallAsync(new ResizeImage(image))).ThrowIfFailed();
}

await host.StopAsync();

Console.WriteLine($"acta.executions: {string.Join(", ", executions.OrderBy(pair => pair.Key).Select(pair => $"{pair.Key} {pair.Value}"))}");
Console.WriteLine($"acta.executions.duration: {durations.Count} measurements");

namespace Acta.Learn.Metrics
{
    public sealed record ResizeImage(string File);

    public static class ResizeImageJob
    {
        [Job("resize-image", MaxAttempts = 2, Backoff = "0s")]
        public static Task Handle(ResizeImage image, JobContext ctx)
        {
            if (image.File == "broken-once.png" && ctx.ExecutionNumber == 1)
            {
                throw new InvalidOperationException("the file was still being uploaded");
            }
            return Task.CompletedTask;
        }
    }
}
