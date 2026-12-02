// How to start a child job in another namespace
// A parent starts a child in another worker's namespace and waits across the boundary.
using Acta;
using Acta.Learn.CrossNamespaceChild;
using Acta.Learn.CrossNamespaceChild.Billing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

[assembly: JobNamespace("storefront")]

var builder = Host.CreateApplicationBuilder(args);

builder.Services.UseActa(j =>
{
    j.UseLocalDatabase(builder.Configuration);

    // learn: 2. Run a worker for each namespace
    // A child can target any registered namespace: the parent's wait is released when the child finishes,
    // whichever namespace ran it.
    j.AddWorker<StorefrontJobs>();
    j.AddWorker<BillingJobs>();
    // learn: end
});

using var host = builder.Build();
await host.StartAsync();

var jobs = host.Services.GetRequiredService<IJobs>();

var order = await jobs.EnqueueAsync(StorefrontJobs.PlaceOrder(new PlaceOrder("order-7", 99.90m)));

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

    public sealed record OrderConfirmation(string OrderId, string TransactionId);

    public sealed class OrderJobs
    {
        [Job("place-order")]
        public async Task<OrderConfirmation> Handle(PlaceOrder order, JobContext ctx)
        {
            // learn: 3. Start the child with its generated call
            // `BillingJobs.ChargePayment` carries the namespace and the job name, so the parent names neither. The
            // first argument is the child's name: on a re-entry the same name finds the child already enqueued, so it
            // is sent once.
            var charge = await ctx.EnqueueChildAsync("charge", BillingJobs.ChargePayment(new(order.OrderId, order.Amount)));
            // learn: end

            // learn: 4. Wait for the child and read its result
            var outcome = await ctx.WaitChildAsync(charge);
            if (!outcome.Succeeded)
            {
                await ctx.FailAsync($"billing declined ({outcome.Status}); see the child's job events for the reason");
            }

            var receipt = await ctx.GetChildResultAsync<PaymentReceipt>(charge);
            // learn: end
            return new OrderConfirmation(order.OrderId, receipt.TransactionId);
        }
    }
}
