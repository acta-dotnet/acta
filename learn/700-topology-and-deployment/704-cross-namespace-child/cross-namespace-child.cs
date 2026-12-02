// How to start a child job in another namespace
// A parent starts a child in another worker's namespace and waits across the boundary.
using Acta;
using Acta.Learn.CrossNamespaceChild;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

[assembly: JobNamespace("storefront")]

var builder = Host.CreateApplicationBuilder(args);

builder.Services.UseActa(j =>
{
    j.UseLocalDatabase(builder.Configuration);

    // learn: 1. Run a worker for each namespace
    // A child can target any registered namespace: the parent's wait is released when the child finishes,
    // whichever namespace ran it.
    j.AddWorker<StorefrontJobs>();
    j.AddWorker<BillingJobs>();
    // learn: end
});

using var host = builder.Build();
await host.StartAsync();

var jobs = host.Services.GetRequiredService<IJobs>();

var order = await jobs.EnqueueAsync(
    new EnqueueJobRequest("storefront", "place-order", JobPayload.Json(new PlaceOrder("order-7", 99.90m))),
    CancellationToken.None
);

while (true)
{
    var status = (await jobs.GetStatusAsync(order))?.Status;
    if (status is { } s && s.IsFinished)
    {
        break;
    }
    await Task.Delay(100);
}

Console.WriteLine($"order finished: {await jobs.GetResultAsync<OrderConfirmation>(order)}");

await host.StopAsync();

namespace Acta.Learn.CrossNamespaceChild
{
    public sealed record PlaceOrder(string OrderId, decimal Amount);

    public sealed record ChargePayment(string OrderId, decimal Amount);

    public sealed record PaymentReceipt(string TransactionId);

    public sealed record OrderConfirmation(string OrderId, string TransactionId);

    public sealed class OrderJobs
    {
        [Job("place-order")]
        public async Task<OrderConfirmation> Handle(PlaceOrder order, JobContext ctx)
        {
            // learn: 2. Name the child's namespace and job
            // The raw EnqueueChildAsync overload names an explicit (namespace, job) route. The first argument is
            // the child's name: on a re-entry the same name finds the child already enqueued, so it is sent once.
            var charge = await ctx.EnqueueChildAsync(
                "charge",
                "billing",
                "charge-payment",
                JobPayload.Json(new ChargePayment(order.OrderId, order.Amount))
            );
            // learn: end

            // learn: 3. Wait for the child and read its result
            var outcome = await ctx.WaitChildAsync(charge);
            if (!outcome.Succeeded)
            {
                await ctx.FailAsync($"billing declined ({outcome.Status}); see the child's job events for the reason");
            }

            var receipt = await ctx.GetChildResultAsync<PaymentReceipt>(charge);
            // learn: end
            return new OrderConfirmation(order.OrderId, receipt.TransactionId);
        }

        [Job("charge-payment")]
        public async Task<PaymentReceipt> Charge(ChargePayment charge, CancellationToken ct)
        {
            await Task.Delay(200, ct);
            Console.WriteLine($"[billing] charged {charge.Amount:0.00} EUR for {charge.OrderId}");
            return new PaymentReceipt($"tx-{charge.OrderId}");
        }
    }

    // A project declares one namespace, so the billing namespace's manifest is this project's jobs declared again under
    // "billing".
    public sealed class BillingJobs : IJobManifest
    {
        public static JobDescriptorManifest Descriptors { get; } = StorefrontJobs.Descriptors with { JobNamespace = "billing" };
    }
}
