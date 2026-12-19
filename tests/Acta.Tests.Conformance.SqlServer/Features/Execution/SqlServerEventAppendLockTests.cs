using Acta.Tests.Conformance.SqlServer.Testing;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.SqlServer.Features.Execution;

/// <summary>
/// The turn a plain SQL Server completion takes to append its events (docs/sql-internals.md, "Event append lock"). It
/// protects no row, so a completion that stopped taking it, or kept it until the commit, would only be slower.
/// </summary>
[Deploys("add-numbers")]
public sealed class SqlServerEventAppendLockTests : ActaRuntimeTestBase<SqlServerConformanceFixture, JobsOf<SqlServerEventAppendLockTests>>
{
    // A fact holds a finished job's rows in an open transaction, which would stall any spec that scans jobs.
    protected override bool OwnSchema => true;

    private ExecutionOperations Execution => Services.GetRequiredService<ExecutionOperations>();

    [Fact(DisplayName = "A plain completion waits its turn to append its namespace's events")]
    public async Task A_plain_completion_takes_the_append_lock()
    {
        var ct = TestContext.Current.CancellationToken;
        var plain = await PlainCompletionAsync(ct);
        await using var connection = await Db.OpenConnectionAsync(ct);
        await using var holder = await connection.BeginTransactionAsync(ct);
        await using (var hold = connection.CreateCommand())
        {
            hold.Transaction = holder;
            hold.CommandText =
                $"EXEC sp_getapplock N'{Db.Schema}.events.{Runtime.RegisteredNamespaceIds[TestNamespace]}', 'Exclusive', 'Transaction', -1";
            await hold.ExecuteNonQueryAsync(ct);
        }

        var landing = Execution.CompleteExecutionsAsync(plain, ct);
        await LockWaitProbe.WaitAsync(Db, "complete_executions", LockWait.ApplicationLock, landing, holder, ct);
        await holder.RollbackAsync(ct);

        Assert.Equal(CompleteExecutionsAction.Completed, Assert.Single((await landing).Rows).Action);
    }

    [Fact(DisplayName = "A completion gives the turn back before it commits")]
    public async Task The_append_lock_is_released_before_the_commit()
    {
        var ct = TestContext.Current.CancellationToken;
        var first = await PlainCompletionAsync(ct);
        var second = await PlainCompletionAsync(ct);
        await using var connection = await Db.OpenConnectionAsync(ct);
        await using var open = await connection.BeginTransactionAsync(ct);

        // The plain path answers a row only for a completion that did not land.
        Assert.Empty(
            await Db.ExecuteInTransactionAsync(
                open,
                new StoreCommand("CompleteExecutions"),
                cmd =>
                {
                    cmd.Add(Db.Dialect, ActaSchema.JobState.LeasedByWorkerId, first.WorkerId);
                    Db.Dialect.BindCompleteExecutions(cmd, first, Db.Schema);
                },
                DbProjectionResolver.Resolve<CompleteExecutionsRow>(),
                ct
            )
        );

        var behind = await Execution.CompleteExecutionsAsync(second, ct).WaitAsync(SpecWaits.Gate, ct);
        Assert.Equal(CompleteExecutionsAction.Completed, Assert.Single(behind.Rows).Action);
    }

    // The completion of a new job claimed by the namespace's one worker, not sent.
    private async Task<CompleteExecutionsCommand> PlainCompletionAsync(CancellationToken ct)
    {
        var ns = Runtime.RegisteredNamespaceIds[TestNamespace];
        var workerId = await ChaosSpecHelpers.WorkerIdAsync(Db, ns, ct);
        var enqueued = await Jobs.EnqueueAsync(
            new EnqueueJobRequest(TestNamespace, "add-numbers", JobPayload.Json(new AddNumbers(1, 2))),
            ct
        );
        var claimed = Assert.Single(await Execution.ClaimJobAsync(ns, workerId, 30, enqueued.JobId, ct));
        var command = new CompleteExecutionsCommand(workerId, [CompletionTestOps.Landing(claimed)]);
        Assert.True(command.IsPlain);
        return command;
    }
}
