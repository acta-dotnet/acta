using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acta.Tests.Conformance.Testing;

/// <summary>One claimed execution: the context its handler would get, over an attempt entry a test can cancel.</summary>
internal sealed record ClaimedAttempt(ClaimedJob Claim, int WorkerId, InFlightJob Entry, RuntimeJobContext Ctx) : IDisposable
{
    public const int LeaseTtlSeconds = 300;

    public ExecutionFence Fence => new(Claim.JobId, Claim.ExecutionNumber, WorkerId);

    public void Dispose() => Entry.Dispose();

    /// <summary>Claims <paramref name="job"/> for <paramref name="workerId"/> and builds the context over that claim.</summary>
    public static async Task<ClaimedAttempt> ClaimAsync(
        IServiceProvider services,
        string jobNamespace,
        int namespaceId,
        string jobName,
        EnqueueJobResponse job,
        int workerId,
        CancellationToken ct
    )
    {
        var execution = services.GetRequiredService<ExecutionOperations>();
        var claim = Assert.Single(await execution.ClaimJobAsync(namespaceId, workerId, LeaseTtlSeconds, job, ct));
        var entry = new InFlightJob(claim, leaseRunway: null, ct);
        var ctx = new RuntimeJobContext(
            claim,
            jobName: jobName,
            namespaceName: jobNamespace,
            namespaceId: namespaceId,
            leaseTtlSeconds: LeaseTtlSeconds,
            jobOperations: services.GetRequiredService<JobsOperations>(),
            signals: services.GetRequiredService<SignalsOperations>(),
            alerts: services.GetRequiredService<AlertsOperations>(),
            executionStore: execution,
            serializers: services.GetRequiredService<IJobPayloadSerializerRegistry>(),
            locks: services.GetRequiredService<LocksOperations>(),
            firing: null,
            deadlineAtUtc: null,
            cancellationToken: entry.AttemptToken,
            inFlightJob: entry,
            workerId: workerId,
            clock: services.GetRequiredService<IActaClock>()
        );
        return new ClaimedAttempt(claim, workerId, entry, ctx);
    }
}
