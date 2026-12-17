using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Operations.Workers;

/// <summary>
/// A beat's renewal skips a row another transaction holds, and a row held at every ask of a beat is one a handler's
/// own writes or its children's landings hold without a gap. The beat's last ask waits for that row. The spec's beat is
/// four times <see cref="SpecWaits.Gate"/>, so the wait a beat allows equals that guard and a slow runner cannot end it
/// before the fact releases the row. SQLite runs one writer at a time and skips no row.
/// </summary>
[ConformanceSpec(
    "execution.lease-renewal-waits",
    "A beat waits for a held row its skipping asks could not renew",
    Area = "Execution",
    Contract = "A beat renews an execution whose row every skipping ask found held by waiting for the row, and a wait that is cancelled leaves the lease as it was."
)]
[Deploys("drain-gate")]
public sealed class ExtendJobLeaseSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<ExtendJobLeaseSpec>>
{
    private const string WaitingRenewal = "SET lease_expires_at_utc";

    protected override void ConfigureServices(IServiceCollection services, string testNamespace)
    {
        base.ConfigureServices(services, testNamespace);
        services.Configure<JobsOptions>(o => o.Advanced.HeartbeatInterval = SpecWaits.Gate * 4);
    }

    [Fact(DisplayName = "A beat renews a running job whose row stayed held through its skipping asks, once the holder ends")]
    public async Task A_beat_renews_a_row_held_through_its_skipping_asks()
    {
        var ct = TestContext.Current.CancellationToken;
        SkipOnSqlite();
        await InFlightAsync(async job =>
        {
            await using var connection = await Db.OpenConnectionAsync(ct);
            await using var holder = await RowLockGate.HoldAsync(Db, connection, "jobs_state", "job_id", job.Id, ct);

            var beat = Runtime.RunHeartbeatOnceAsync(ct);
            await LockWaitProbe.WaitAsync(Db, WaitingRenewal, LockWait.Row, beat, holder, ct);
            await holder.CommitAsync(ct);

            Assert.True(await beat, "the heartbeat pass was not answered");
            Assert.True((await ReadJobAsync(job.Id, ct)).LeaseExpiresAtUtc > job.LeaseExpiresAtUtc);
        });
    }

    [Fact(DisplayName = "A waiting renewal whose wait is cancelled ends as a cancellation and leaves the lease as it was")]
    public async Task A_cancelled_wait_leaves_the_lease()
    {
        var ct = TestContext.Current.CancellationToken;
        SkipOnSqlite();
        await InFlightAsync(async job =>
        {
            await using var connection = await Db.OpenConnectionAsync(ct);
            await using var holder = await RowLockGate.HoldAsync(Db, connection, "jobs_state", "job_id", job.Id, ct);

            using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var renewal = RenewAsync(job, job.ExecutionNumber, wait.Token);
            await LockWaitProbe.WaitAsync(Db, WaitingRenewal, LockWait.Row, renewal, holder, ct);
            await wait.CancelAsync();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => renewal);
            await holder.CommitAsync(ct);
            Assert.Equal(job.LeaseExpiresAtUtc, (await ReadJobAsync(job.Id, ct)).LeaseExpiresAtUtc);
        });
    }

    [Fact(DisplayName = "A waiting renewal answers false for an execution the worker no longer holds, and moves no lease")]
    public async Task A_renewal_of_another_execution_moves_nothing()
    {
        var ct = TestContext.Current.CancellationToken;
        await InFlightAsync(async job =>
        {
            Assert.False(await RenewAsync(job, job.ExecutionNumber + 1, ct));
            Assert.Equal(job.LeaseExpiresAtUtc, (await ReadJobAsync(job.Id, ct)).LeaseExpiresAtUtc);
            Assert.True(await RenewAsync(job, job.ExecutionNumber, ct));
        });
    }

    private void SkipOnSqlite()
    {
        if (Db.Provider == DbProvider.Sqlite)
        {
            Assert.Skip("SQLite runs one writer at a time, so no renewal finds a row held.");
        }
    }

    private async Task<bool> RenewAsync(TestJobRow job, long executionNumber, CancellationToken ct)
    {
        var leaseTtl = Services.GetRequiredService<IOptions<JobsOptions>>().Value.Advanced.LeaseTtlSeconds;
        var command = new ExtendJobLeaseCommand(job.LeasedByWorkerId!.Value, leaseTtl, job.Id, executionNumber);
        return (await Services.GetRequiredService<WorkersOperations>().ExtendJobLeaseAsync(command, ct)).Renewed;
    }

    // Runs the fact while a handler of this namespace's worker is in flight, then lets the handler finish.
    private async Task InFlightAsync(Func<TestJobRow, Task> fact)
    {
        var ct = TestContext.Current.CancellationToken;
        DrainGate.Reset(TestNamespace);
        var enqueued = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "drain-gate", JobPayload.None), ct);
        using var host = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var run = Runtime.RunAsync(host.Token);
        try
        {
            await DrainGate.Entered(TestNamespace).WaitAsync(SpecWaits.Gate, ct);
            await fact(await ReadJobAsync(enqueued.JobId, ct));
            DrainGate.Release(TestNamespace);
            await SpecWaits.RepeatUntilAsync(
                async () => (await ReadJobAsync(enqueued.JobId, ct)).Status,
                status => status == JobStatus.Succeeded,
                ct
            );
        }
        finally
        {
            DrainGate.Release(TestNamespace);
            await host.CancelAsync();
            await run.WaitAsync(SpecWaits.Gate, CancellationToken.None).ContinueWith(_ => { }, TaskScheduler.Default);
        }
    }
}
