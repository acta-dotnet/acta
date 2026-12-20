using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acta.Tests.Conformance.Operations.Maintenance;

/// <summary>
/// The job delete lets a stopped recurring job go once nothing schedules it, so a batch takes its namespace's schedule
/// lock shared before it reads: a schedule write, which holds the lock exclusive, runs wholly before the batch or wholly
/// after it. SQLite runs one writer at a time and takes no such lock.
/// </summary>
[ConformanceSpec(
    "purge-expired-jobs.schedule-lock",
    "The job delete waits out a schedule write",
    Area = "Retention",
    Contract = "A batch of the job delete waits for a schedule write that holds its namespace's schedule lock, so no recurring job goes under a schedule being written."
)]
public sealed class PurgeExpiredJobsScheduleLockSpec : ActaStorageTestBase<ConformanceFixture>
{
    [Fact(
        DisplayName = "The job delete waits for its namespace's schedule lock while a schedule write holds it, and goes on once it is released"
    )]
    public async Task The_job_delete_waits_for_the_schedule_lock_a_schedule_write_holds()
    {
        Assert.SkipWhen(Db.Provider == DbProvider.Sqlite, "SQLite runs one writer at a time, so no job delete waits on a schedule write.");
        var ct = TestContext.Current.CancellationToken;
        var cutoff = await Services.GetRequiredService<IActaClock>().GetUtcNowAsync(ct);
        await using var connection = await Db.OpenConnectionAsync(ct);
        await using var write = await connection.BeginTransactionAsync(ct);
        await ScheduleLockGate.HoldAsync(Db, connection, write, TestNamespaceId, exclusive: true, ct);

        var purge = Services
            .GetRequiredService<MaintenanceOperations>()
            .PurgeExpiredJobsAsync(new PurgeExpiredJobsCommand(TestNamespaceId, cutoff, BatchSize: 10), ct);
        await LockWaitProbe.WaitAsync(Db, PurgeSql, LockWait.ApplicationLock, purge, write, ct);
        await write.RollbackAsync(ct);

        Assert.Equal(0, (await purge.WaitAsync(SpecWaits.Gate, ct)).Purged);
    }

    private string PurgeSql => Db.Provider == DbProvider.SqlServer ? "@p_after_retention_utc" : "purge_expired_jobs_lock";
}
