// How to run every test class in one schema
// One schema is migrated once for the whole run. Each test class gets a namespace of its own, so its jobs never meet
// another class's.
using Acta.Testing;
using Xunit;

namespace Acta.Learn.TestsInOneSchema;

public sealed class FirstClassTests(ActaHostFixture acta) : ActaTestBase(acta)
{
    [Fact]
    public async Task Runs_its_own_job_in_its_own_namespace()
    {
        // learn: 3. Enqueue and run as always
        // The input enqueues in this class's namespace. `RunOnceAsync(Namespace)` runs a job of that namespace only.
        await Jobs.EnqueueAsync(new Echo("first"), ct: Ct);
        Assert.Equal(ActaRunStatus.Completed, await Host.RunOnceAsync(Namespace, Ct));
        // learn: end

        var job = Assert.Single((await Jobs.ListAsync(new ListJobsQuery(Namespace, JobName: "echo"), Ct)).Items);
        Assert.Equal(JobStatusCode.Succeeded, job.Status);
        Assert.Equal("first", (await Jobs.GetResultAsync<EchoResult>(job.JobRef, Ct)).Message);
    }
}

public sealed class SecondClassTests(ActaHostFixture acta) : ActaTestBase(acta)
{
    [Fact]
    public async Task Runs_its_own_job_in_its_own_namespace()
    {
        await Jobs.EnqueueAsync(new Echo("second"), ct: Ct);
        Assert.Equal(ActaRunStatus.Completed, await Host.RunOnceAsync(Namespace, Ct));

        var job = Assert.Single((await Jobs.ListAsync(new ListJobsQuery(Namespace, JobName: "echo"), Ct)).Items);
        Assert.Equal(JobStatusCode.Succeeded, job.Status);
        Assert.Equal("second", (await Jobs.GetResultAsync<EchoResult>(job.JobRef, Ct)).Message);
    }
}
