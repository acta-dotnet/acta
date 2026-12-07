using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Acta.Tests.Conformance.Testing;

/// <summary>Completes claimed attempts the way the worker's finalizer does: rows through <c>complete_executions</c>.</summary>
internal static class CompletionTestOps
{
    /// <summary>A landing for <paramref name="claimed"/> with no result: Succeeded, or Failed when not <paramref name="succeeded"/>.</summary>
    public static CompleteExecutionsValues Landing(ClaimedJob claimed, bool succeeded = true) =>
        new(
            claimed.JobId,
            claimed.ExecutionNumber,
            succeeded,
            JobPayloadFormat.None.Id,
            ReadOnlyMemory<byte>.Empty,
            succeeded ? EventCode.JobExecutionSucceeded : EventCode.JobFailed,
            null,
            null,
            null,
            claimed.WaitMs,
            null,
            null
        )
        {
            HasLane = claimed.LaneId is not null,
            HasParent = claimed.ParentJobId is not null,
            HasSchedule = claimed.ScheduleId is not null,
        };

    /// <summary>Writes <paramref name="row"/> alone as <paramref name="workerId"/> and answers its row.</summary>
    public static async Task<CompleteExecutionsRow> CompleteAsync(
        this ExecutionOperations execution,
        int workerId,
        CompleteExecutionsValues row,
        CancellationToken ct
    ) => Assert.Single((await execution.CompleteExecutionsAsync(new CompleteExecutionsCommand(workerId, [row]), ct)).Rows);

    /// <summary>Claims and starts <paramref name="job"/> as its namespace's one worker and hands back its landing, unsent.</summary>
    public static async Task<Func<Task<CompleteExecutionsRow>>> StartedAsync(
        IServiceProvider services,
        int namespaceId,
        EnqueueJobResponse job,
        CancellationToken ct
    )
    {
        var execution = services.GetRequiredService<ExecutionOperations>();
        var leaseTtl = services.GetRequiredService<IOptions<JobsOptions>>().Value.Advanced.LeaseTtlSeconds;
        var workerId = await ChaosSpecHelpers.WorkerIdAsync(services.GetRequiredService<IDbSession>(), namespaceId, ct);
        var claimed = Assert.Single(await execution.ClaimJobAsync(namespaceId, workerId, leaseTtl, job.JobId, ct));
        return () => execution.CompleteAsync(workerId, Landing(claimed), ct);
    }
}
