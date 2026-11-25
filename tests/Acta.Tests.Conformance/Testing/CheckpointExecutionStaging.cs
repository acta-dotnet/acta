using Xunit;

namespace Acta.Tests.Conformance.Testing;

/// <summary>
/// Credits a job's checkpoints of one kind to an execution, as that execution's write would leave them, so a fact can prove
/// that a later write from outside the job's executions clears the number rather than leaving it on a row it no longer
/// describes.
/// </summary>
internal static class CheckpointExecutionStaging
{
    public static async Task CreditAsync(
        IDbSession db,
        long jobId,
        CheckpointKindCode kind,
        CancellationToken ct,
        long executionNumber = 1
    ) =>
        Assert.True(
            await db.From<CheckpointEntity>()
                .Where(c => c.JobId == jobId && c.Kind == kind)
                .UpdateOnlyAsync(() => new CheckpointEntity { ExecutionNumber = executionNumber }, ct) > 0,
            $"job {jobId} holds no checkpoint of that kind to credit"
        );
}
