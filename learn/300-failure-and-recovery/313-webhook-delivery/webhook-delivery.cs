// How to deliver a webhook: retry while the receiver is down, stop when it refuses
// A thrown exception is retried. `DoNotRetry<T>` names the exception that can never succeed, so a refusal ends the
// job at once and an outage keeps its retries.
using System.Net;
using Acta;
using Acta.Learn.WebhookDelivery;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

[assembly: JobNamespace("webhook-delivery")]

var builder = Host.CreateApplicationBuilder(args);

builder.Services.UseActa(j =>
{
    j.UseLocalDatabase(builder.Configuration);
    // learn: 2. Name the exception that is never retried
    // Acta retries every exception it has no reason to call final: only the application knows that a type can never
    // succeed. This line says it once, for every job in the app, and a type derived from `WebhookRefused` counts
    // too.
    j.DoNotRetry<WebhookRefused>();
    // learn: end
    j.AddWorker<WebhookDeliveryJobs>();
});
builder.Services.AddSingleton(new HttpClient(new FakeReceiver()));

// Quiet the framework's failure logging; both jobs fail on purpose.
builder.Logging.AddFilter("Acta", LogLevel.Error);

using var host = builder.Build();
await host.StartAsync();

var jobs = host.Services.GetRequiredService<IJobs>();

var toShop = await jobs.EnqueueAsync(new DeliverWebhook("https://shop.example/hooks", "order o-17 paid"));
var toOldShop = await jobs.EnqueueAsync(new DeliverWebhook("https://old-shop.example/hooks", "order o-17 paid"));

var delivered = await toShop.WaitAsync();
var refused = await toOldShop.WaitAsync();

Console.WriteLine($"shop.example: {delivered.Status} on execution {(await jobs.GetAsync(toShop))!.ExecutionNumber}");
Console.WriteLine($"old-shop.example: {refused.Status} on execution {(await jobs.GetAsync(toOldShop))!.ExecutionNumber}, never retried");

await host.StopAsync();

namespace Acta.Learn.WebhookDelivery
{
    public sealed record DeliverWebhook(string Url, string Body);

    public sealed class WebhookRefused(string message) : Exception(message);

    public sealed class DeliverWebhookJob(HttpClient http)
    {
        // learn: 1. Throw one exception for a refusal and another for an outage
        // A receiver that answers 4xx has read the request and said no: sending it again changes nothing. 408 and 429
        // are the two that ask for another try. Everything else, a 5xx or no answer at all, leaves as the
        // `HttpRequestException` that `EnsureSuccessStatusCode` and `PostAsync` throw, and the job's five attempts
        // cover it.
        [Job("deliver-webhook", MaxAttempts = 5, Backoff = "1s")]
        public async Task Handle(DeliverWebhook hook, CancellationToken ct)
        {
            using var response = await http.PostAsync(hook.Url, new StringContent(hook.Body), ct);
            if ((int)response.StatusCode is >= 400 and < 500 and not 408 and not 429)
            {
                throw new WebhookRefused($"{hook.Url} answered {(int)response.StatusCode}");
            }
            response.EnsureSuccessStatusCode();
            Console.WriteLine($"Delivered to {hook.Url}");
        }
        // learn: end
    }

    /// <summary>Stands in for two receivers: one is down for its first two requests, the other is gone for good.</summary>
    public sealed class FakeReceiver : HttpMessageHandler
    {
        private int _requests;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var status =
                request.RequestUri!.Host == "old-shop.example" ? HttpStatusCode.Gone
                : Interlocked.Increment(ref _requests) <= 2 ? HttpStatusCode.ServiceUnavailable
                : HttpStatusCode.OK;
            Console.WriteLine($"{request.RequestUri.Host} answers {(int)status}");
            return Task.FromResult(new HttpResponseMessage(status));
        }
    }
}
