// How to keep calls to a partner API under its quota
// `RateLimit` caps how often a job's attempts start. Two jobs that call the same partner share one meter through
// `RateName`, so the partner sees one paced stream of calls.
using System.Diagnostics;
using Acta;
using Acta.Learn.PartnerApiQuota;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

[assembly: JobNamespace("partner-api-quota")]

var builder = Host.CreateApplicationBuilder(args);

builder.Services.UseActa(j =>
{
    j.UseLocalDatabase(builder.Configuration);
    j.AddWorker<PartnerApiQuotaJobs>();
});
builder.Services.AddSingleton<FakePartner>();

using var host = builder.Build();
await host.StartAsync();

var jobs = host.Services.GetRequiredService<IJobs>();
var partner = host.Services.GetRequiredService<FakePartner>();

var pushes = new List<JobHandle>();
for (var n = 1; n <= 12; n++)
{
    pushes.Add(await jobs.EnqueueAsync(new PushOrder($"o-{n}")));
}
for (var n = 1; n <= 8; n++)
{
    pushes.Add(await jobs.EnqueueAsync(new PushRefund($"r-{n}")));
}
foreach (var push in pushes)
{
    (await push.WaitAsync()).ThrowIfFailed();
}

// learn: 2. Read the quota the way the partner counts it
// The meter lets one second's worth of its rate start at once, then keeps to the rate: `4/s` can start up to eight
// in one second. This partner allows eight calls a second, so the jobs declare half of it.
var calls = partner.Calls;
var seconds = (calls[^1] - calls[0]).TotalSeconds;
var most = calls.Max(from => calls.Count(at => at >= from && at < from + TimeSpan.FromSeconds(1)));
Console.WriteLine($"The partner saw {calls.Count} calls over {seconds:F1} seconds, at most {most} in any one second.");

// learn: end
Console.WriteLine($"Twenty calls were spread over more than three seconds: {calls.Count == 20 && seconds > 3}");

await host.StopAsync();

namespace Acta.Learn.PartnerApiQuota
{
    public sealed record PushOrder(string OrderId);

    public sealed record PushRefund(string RefundId);

    public sealed class PartnerJobs(FakePartner partner)
    {
        // learn: 1. Give both jobs one meter
        // `RateLimit = "4/s"` lets four attempts start each second, a retry included. `RateName` names the meter:
        // without it each job has a meter of its own, and the partner would see both rates added up. A job that
        // arrives early is not failed and spends no retry; it is booked the next free turn.
        [Job("push-order", RateLimit = "4/s", RateName = "partner-api")]
        public void Order(PushOrder push) => partner.Call();

        [Job("push-refund", RateLimit = "4/s", RateName = "partner-api")]
        public void Refund(PushRefund push) => partner.Call();
        // learn: end
    }

    /// <summary>Stands in for the partner's API: it notes when each call arrived.</summary>
    public sealed class FakePartner
    {
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly List<TimeSpan> _calls = [];

        public List<TimeSpan> Calls
        {
            get
            {
                lock (_calls)
                {
                    return [.. _calls.Order()];
                }
            }
        }

        public void Call()
        {
            lock (_calls)
            {
                _calls.Add(_clock.Elapsed);
            }
        }
    }
}
