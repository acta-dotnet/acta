// How to build a checkout that waits for a review and a timer
// One handler reads top to bottom as a checkout: wait for a fraud review, reserve, charge, wait out a settlement
// window, send the receipt. Each stage is a signal, a step, a variable, or a timer that survives a restart.
using Acta;
using Acta.Labs;
using Acta.Learn.DurableCheckout;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

[assembly: JobNamespace("checkout-lab")]

var builder = Host.CreateApplicationBuilder(args);
var runId = Guid.NewGuid().ToString("N")[..16];
var scenario = new CheckoutLabScenario(
    Namespace: CheckoutLabJobs.Descriptors.JobNamespace,
    OrderId: $"order-{runId}",
    RejectFraudReview: args.Contains("--reject", StringComparer.OrdinalIgnoreCase)
);

builder.Services.AddSingleton(scenario);
builder.Services.AddSingleton(new LearnLab(builder.Configuration, args));

builder.Services.UseActa(j =>
{
    j.UseLocalDatabase(builder.Configuration);
    j.AddWorker<CheckoutLabJobs>();
});

builder.Services.AddHostedService<Primer>();

await builder.Build().RunAsync();
