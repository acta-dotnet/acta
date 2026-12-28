using Acta.Testing;
using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Scenarios;

[ConformanceSpec(
    "testing.variable-lock",
    "The test host's variable helper waits for a claim of its job and is then refused",
    Area = "Testing",
    Contract = "IActaTestHost.SetVariableAsync locks the job's row before it writes, so a value never lands under an attempt that started meanwhile."
)]
[Deploys("add-numbers")]
public sealed class TestHostVariableLockSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<TestHostVariableLockSpec>>
{
    // The fact holds a job's row until the helper waits on it, which would stall a spec that scans the table.
    protected override bool OwnSchema => true;

    [Fact(DisplayName = "A variable set that waited on a claim of its job writes nothing")]
    public async Task A_set_behind_a_claim_writes_nothing()
    {
        Assert.SkipWhen(Db.Provider == DbProvider.Sqlite, "SQLite runs one writer at a time, so no write waits on another.");
        var ct = TestContext.Current.CancellationToken;
        var job = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "add-numbers", JobPayload.Json(new AddNumbers(2, 3))), ct);

        await using var connection = await Db.OpenConnectionAsync(ct);
        await using var claim = await connection.BeginTransactionAsync(ct);
        await using (var claiming = connection.CreateCommand())
        {
            claiming.Transaction = claim;
            claiming.CommandText =
                $"UPDATE {Db.Qualify("jobs_state")} SET job_status_code = {(byte)JobStatus.Executing}, execution_number = 1, "
                + $"leased_by_worker_id = {JobStateStaging.StagedWorkerId}, lease_expires_at_utc = modified_at_utc WHERE job_id = {job.JobId}";
            Assert.Equal(1, await claiming.ExecuteNonQueryAsync(ct));
        }

        var setting = TestStagingSql.SetVariableAsync(Db, job.JobId, "last-invoice", JobPayload.Json(1041L), ct);
        await LockWaitProbe.WaitAsync(Db, "failure_count = failure_count", LockWait.Row, setting, claim, ct);
        await claim.CommitAsync(ct);

        Assert.False(await setting.WaitAsync(SpecWaits.Gate, ct));
        Assert.Equal(0, await CountVariableAsync(job.JobId, "last-invoice", ct));
    }
}
