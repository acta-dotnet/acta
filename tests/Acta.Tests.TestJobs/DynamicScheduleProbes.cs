using System.Collections.Concurrent;
using Acta;

namespace TestJobs;

public sealed record DynamicReportInput(string Region);

public sealed record DynamicReportOutcome(string Region, string? Tenant);

public sealed record DynamicGateInput(string GateKey);

public sealed record DynamicGateOutcome(string GateKey, string? Tenant);

/// <summary>
/// PerOccurrence handlers used by dynamic runtime schedule conformance specs to prove typed payload serialization,
/// tenant delivery, live admission, and in-flight settlement after hard deletion of the schedule.
/// </summary>
public static class DynamicScheduleProbes
{
    public static readonly ConcurrentDictionary<string, (TaskCompletionSource Entered, TaskCompletionSource Release)> Gates = new(
        StringComparer.Ordinal
    );

    [Job("dynamic-report", ScheduledDelivery = ScheduledDeliveryCode.PerOccurrence)]
    public static Task<DynamicReportOutcome> Report(DynamicReportInput input, JobContext ctx) =>
        Task.FromResult(new DynamicReportOutcome(input.Region, ctx.TenantName));

    [Job("dynamic-gate", ScheduledDelivery = ScheduledDeliveryCode.PerOccurrence)]
    public static async Task<DynamicGateOutcome> Gate(DynamicGateInput input, JobContext ctx, CancellationToken ct)
    {
        if (Gates.TryGetValue(input.GateKey, out var gate))
        {
            gate.Entered.TrySetResult();
            await gate.Release.Task.WaitAsync(ct);
        }

        return new DynamicGateOutcome(input.GateKey, ctx.TenantName);
    }
}
