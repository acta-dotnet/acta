using Acme.Shop;
using Acme.Shop.Shipping;
using Acta;
using Microsoft.Extensions.Hosting;

[assembly: JobNamespace("shipping")]

var builder = Host.CreateApplicationBuilder(args);

builder.Services.UseActa(j =>
{
    j.UseLocalDatabase(builder.Configuration);

    // ShippingJobs is the generated manifest (the namespace this project declares + "Jobs").
    j.AddWorker<ShippingJobs>();
});

using var host = builder.Build();

Console.WriteLine("Shipping worker: owns the shipping namespace. Drains the backlog on start.");

await host.RunAsync();
