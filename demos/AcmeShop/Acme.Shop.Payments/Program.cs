using Acme.Shop;
using Acme.Shop.Payments;
using Acta;
using Microsoft.Extensions.Hosting;

[assembly: JobNamespace("payments")]

var builder = Host.CreateApplicationBuilder(args);

builder.Services.UseActa(j =>
{
    j.UseLocalDatabase(builder.Configuration);

    // PaymentsJobs is the generated manifest (the namespace this project declares + "Jobs").
    j.AddWorker<PaymentsJobs>();
});

using var host = builder.Build();

Console.WriteLine("Payments worker: owns the payments namespace. Hands shipping off durably.");

await host.RunAsync();
