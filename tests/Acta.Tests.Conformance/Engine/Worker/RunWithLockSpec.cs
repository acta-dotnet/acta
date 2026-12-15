using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Engine.Worker;

/// <summary>
/// Conformance for <c>ctx.RunWithLockAsync</c> through the worker: a lock one job is inside keeps another job's action
/// from running, a spent wait budget throws, and the lock is free again however the action ended. The lock's row is
/// keyed by its namespace, so the same key in another namespace is another lock. A holder whose lease ran out while it
/// was still writing carries a smaller number than the one that took the lock from it, so the user's table can refuse it.
/// </summary>
[ConformanceSpec(
    "handler-lock.exclusion",
    "A handler lock admits one job's action at a time and is free when it ends",
    Area = "Execution",
    Contract = "RunWithLockAsync runs one job's action at a time, throws when its wait budget is spent, frees the lock however the action ends, and hands out growing tokens."
)]
[Deploys("lock-contender", "lock-holder")]
public sealed class RunWithLockSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<RunWithLockSpec>>
{
    [Fact(DisplayName = "A job that asks for a lock another job is inside never runs its action and fails with the timeout")]
    public async Task A_held_lock_keeps_the_other_action_out()
    {
        var ct = TestContext.Current.CancellationToken;
        LockHolder.Reset(TestNamespace);
        var holder = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "lock-holder", JobPayload.None), ct);
        var holding = Runtime.RunOnceAsync(holder, ct);
        try
        {
            await LockHolder.Entered(TestNamespace).WaitAsync(SpecWaits.Gate, ct);

            // The lock's row carries the namespace, so the same key in another namespace is another row.
            var ns = Runtime.RegisteredNamespaceIds[TestNamespace];
            Assert.Single(
                await Db.From<LockEntity>()
                    .Where(l => l.NamespaceId == ns && l.Kind == LockKind.Lock && l.Key == LockHolder.LockName)
                    .ToListAsync(ct)
            );

            var contender = await ContendAsync("return", ct);
            Assert.Equal(RunOnceStatus.Failed, await Runtime.RunOnceAsync(contender, ct));
            Assert.Equal(0, await InsideNotesAsync(contender.JobId, ct));
            var failed = await ReadLatestEventAsync(contender.JobId, EventCode.JobFailed, ct);
            Assert.Contains($"Could not acquire lock '{LockHolder.LockName}'", failed.EventMessage, StringComparison.Ordinal);
        }
        finally
        {
            LockHolder.Release(TestNamespace);
        }

        Assert.Equal(RunOnceStatus.Succeeded, await holding.WaitAsync(SpecWaits.Gate, ct));

        // The holder's action returned, so the next job is let in.
        var next = await ContendAsync("return", ct);
        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(next, ct));
        Assert.Equal(1, await InsideNotesAsync(next.JobId, ct));
    }

    [Theory(DisplayName = "The lock is free for the next job when the action inside it throws or suspends")]
    [InlineData("throw")]
    [InlineData("wait")]
    public async Task The_lock_is_free_after_the_action_ends(string inside)
    {
        var ct = TestContext.Current.CancellationToken;
        var first = await ContendAsync(inside, ct);
        // A throw fails the job, whose budget is one attempt, and a wait suspends it.
        Assert.Equal(inside == "wait" ? RunOnceStatus.Suspended : RunOnceStatus.Failed, await Runtime.RunOnceAsync(first, ct));
        Assert.Equal(1, await InsideNotesAsync(first.JobId, ct));

        var next = await ContendAsync("return", ct);
        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(next, ct));
        Assert.Equal(1, await InsideNotesAsync(next.JobId, ct));
    }

    [Fact(DisplayName = "A write that arrives after its lock was taken over is refused by the number the next holder wrote")]
    public async Task A_late_write_carries_a_smaller_fencing_token()
    {
        var ct = TestContext.Current.CancellationToken;
        var key = Unique("lock-fence");
        using var first = await ClaimAsync(ct);
        using var second = await ClaimAsync(ct);
        // The user's row: a price, and the number of the last holder that wrote it.
        var (price, fence) = (0, 0L);
        bool Write(int newPrice, long token)
        {
            if (fence > token)
            {
                return false;
            }
            (price, fence) = (newPrice, token);
            return true;
        }

        await first.Ctx.RunWithLockAsync(key, async frozen =>
        {
            // The first holder's lease runs out two milliseconds after it began, while its write is still on the way.
            var ns = Runtime.RegisteredNamespaceIds[TestNamespace];
            var ended = DateTime.UnixEpoch.AddMicroseconds(frozen.FencingToken).AddMilliseconds(2);
            await Db.From<LockEntity>()
                .Where(l => l.NamespaceId == ns && l.Kind == LockKind.Lock && l.Key == key)
                .UpdateOnlyAsync(() => new LockEntity { ExpiresAtUtc = ended }, ct);

            Assert.True(await second.Ctx.RunWithLockAsync(key, held => Task.FromResult(Write(40, held.FencingToken))));

            Assert.False(Write(50, frozen.FencingToken));
        });

        Assert.Equal(40, price);
    }

    [Fact(DisplayName = "An acquire that began first and waited while another job took and released the lock gets the larger token")]
    public async Task A_waiting_acquire_reads_its_token_after_the_wait()
    {
        Assert.SkipWhen(Db.Provider == DbProvider.Sqlite, "SQLite's one writer takes no lock while another transaction holds a row.");
        var ct = TestContext.Current.CancellationToken;
        var key = Unique("lock-waited");
        using var waiting = await ClaimAsync(ct);
        using var quick = await ClaimAsync(ct);

        // Holding the waiting attempt's state row stops its acquire at the fence, before it reaches the lock.
        await using var connection = await Db.OpenConnectionAsync(ct);
        await using var blocker = await RowLockGate.HoldAsync(Db, connection, "jobs_state", "job_id", waiting.Claim.JobId, ct);
        var waited = waiting.Ctx.RunWithLockAsync(key, held => Task.FromResult(held.FencingToken));
        await LockWaitProbe.WaitAsync(Db, "acquire_lock", LockWait.Row, waited, blocker, ct);
        var earlier = await quick.Ctx.RunWithLockAsync(key, held => Task.FromResult(held.FencingToken));
        await blocker.RollbackAsync(ct);

        Assert.True(await waited > earlier);
    }

    private async Task<ClaimedAttempt> ClaimAsync(CancellationToken ct)
    {
        var ns = Runtime.RegisteredNamespaceIds[TestNamespace];
        var job = await ContendAsync("return", ct);
        var worker = await ChaosSpecHelpers.WorkerIdAsync(Db, ns, ct);
        return await ClaimedAttempt.ClaimAsync(Services, TestNamespace, ns, "lock-contender", job, worker, ct);
    }

    private async Task<EnqueueJobResponse> ContendAsync(string inside, CancellationToken ct) =>
        await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "lock-contender", JobPayload.Json(new LockContention(inside))), ct);

    private Task<int> InsideNotesAsync(long jobId, CancellationToken ct) => CountEventsAsync(jobId, EventCode.JobNoteRecorded, ct);
}
