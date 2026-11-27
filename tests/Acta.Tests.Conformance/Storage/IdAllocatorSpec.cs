using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Storage;

/// <summary>
/// What the shared model assumes of a provider's id allocator (docs/architecture-decisions.md, "Provider contract"): a
/// job's events take ids in the order they were written, because the alert projector orders events of one stamp by id.
/// </summary>
[ConformanceSpec(
    "storage.id-allocator",
    "Event ids follow a job's writes",
    Area = "Storage",
    Contract = "A job's event ids rise in the order its events were written."
)]
[Deploys("flaky-recover")]
public sealed class IdAllocatorSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<IdAllocatorSpec>>
{
    private int NamespaceId => Runtime.RegisteredNamespaceIds[TestNamespace];

    [Fact(DisplayName = "A job's events take ids in the order they were written, so a success after a failure closes its alert")]
    public async Task A_success_after_a_failure_closes_its_alert()
    {
        var ct = TestContext.Current.CancellationToken;
        FlakyRecoverProbe.Reset(TestNamespace);
        var job = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "flaky-recover", JobPayload.None), ct);
        await AlertTestOps.RunUntilAttemptsAsync(Runtime, job, () => FlakyRecoverProbe.Attempts(TestNamespace), 2, ct);

        // One pass reads the failure and the success at one aged stamp, which leaves their order to their ids.
        await AlertTestOps.RunAlertsJobAsync(Services, TestNamespace, NamespaceId, job.JobId, options: null, drain: null, ct);

        var failure = await ReadSingleEventAsync(job.JobId, EventCode.JobExecutionFailed, ct);
        var success = await ReadSingleEventAsync(job.JobId, EventCode.JobExecutionSucceeded, ct);
        Assert.Equal(failure.CreatedAtUtc, success.CreatedAtUtc);
        Assert.True(failure.Id < success.Id, $"the success took id {success.Id}, below the failure's {failure.Id}");
        var alert = Assert.Single(await ReadAlertsAsync(NamespaceId, ct));
        Assert.Equal(AlertKindCode.FirstFailure, alert.Kind);
        Assert.NotNull(alert.ResolvedAtUtc);
    }
}
