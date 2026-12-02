// How to run two namespaces in one process
// Each `AddWorker` starts a worker for one namespace. Two of them in one process share the process and the database,
// and never each other's jobs.
using Acta;
using Acta.Learn.NamespacesInOneProcess;
using Acta.Learn.NamespacesInOneProcess.Payments;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

[assembly: JobNamespace("orders")]

var builder = Host.CreateApplicationBuilder(args);

builder.Services.UseActa(j =>
{
    j.UseLocalDatabase(builder.Configuration);

    // learn: 2. Run a worker for each namespace
    // Each AddWorker starts an independent worker owning a distinct namespace (own claim loop, lease
    // identity, heartbeat); they share process and database but never each other's jobs.
    j.AddWorker<OrdersJobs>();
    j.AddWorker<PaymentsJobs>();
    // learn: end
});

using var host = builder.Build();
await host.StartAsync();

var jobs = host.Services.GetRequiredService<IJobs>();

for (var i = 1; i <= 3; i++)
{
    // learn: 3. Enqueue with the generated calls
    // A generated call carries its namespace and job name, so nothing names a namespace at the enqueue. Each job
    // runs on the worker that owns its namespace.
    await jobs.EnqueueAsync(OrdersJobs.ProcessOrder(new ProcessOrder($"order-{i}")));
    await jobs.EnqueueAsync(PaymentsJobs.ChargePayment(new ChargePayment($"order-{i}")));
    // learn: end
}

Console.WriteLine("Enqueued 3 orders and 3 payments. Both workers drain in parallel - Ctrl+C to stop.");

await host.WaitForShutdownAsync();
await host.StopAsync();

namespace Acta.Learn.NamespacesInOneProcess
{
    public sealed record ProcessOrder(string OrderId);

    public static class ProcessOrderJob
    {
        [Job("process-order")]
        public static void Handle(ProcessOrder input) => Console.WriteLine($"processed {input.OrderId}");
    }
}
