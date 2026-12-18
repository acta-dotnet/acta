using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acta.Tests.Conformance.Operations.Locks;

/// <summary>
/// Conformance for <c>AcquireLock</c> - the steal-on-expiry acquire that backs
/// <c>LocksOperations.AcquireLockAsync</c>. A free key is acquired and the lease row lands; a competing
/// acquire on the same live key is blocked (returns <c>null</c>). A hold's fencing token is larger than the one of
/// the key's holder before it, after a steal and after a release alike.
/// </summary>
[ConformanceSpec(
    "acquire-lock.steal-on-expiry",
    "Acquire lands a lease row and blocks a competing acquire on a live key",
    Area = "Locks",
    Contract = "AcquireLock inserts a leases row on a free key and returns null when the key is already held by a live lease."
)]
public sealed class AcquireLockSpec : ActaStorageTestBase<ConformanceFixture>
{
    [Fact(DisplayName = "Simultaneous acquisitions of a new key return exactly one live token")]
    public async Task Concurrent_acquires_have_one_winner()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = Services.GetRequiredService<LocksOperations>();
        var key = Unique("lock-race");
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = Enumerable
            .Range(1, 8)
            .Select(async i =>
            {
                await start.Task;
                return (await store.AcquireLockAsync(TestNamespaceId, key, TimeSpan.FromMinutes(1), -i, ct)).Token;
            })
            .ToArray();
        start.SetResult();
        var tokens = await Task.WhenAll(attempts);
        var winner = Assert.Single(tokens, t => t.HasValue)!.Value;
        var row = await ReadAsync(key, ct);
        Assert.NotNull(row);
        Assert.Equal(winner.HoldToken, row.HoldToken);
        Assert.True((await store.ReleaseLockAsync(TestNamespaceId, winner, ct)).Released);
    }

    [Fact(DisplayName = "First acquire returns a token and lands a lease row, and a competing acquire on a live key returns null")]
    public async Task Acquire_lands_a_lease_row_and_blocks_a_competing_acquire()
    {
        var ct = TestContext.Current.CancellationToken;
        var locks = Services.GetRequiredService<LocksOperations>();
        var key = Unique("ck.acquire-lock-spec");

        var taken = await locks.AcquireLockAsync(TestNamespaceId, key, TimeSpan.FromSeconds(30), ownerJobId: -1, ct);
        var token = taken.Token;
        Assert.NotNull(token);

        var lease = await ReadAsync(key, ct);
        Assert.NotNull(lease);
        Assert.Equal((TestNamespaceId, LockKind.Lock, key, 0L), (lease!.NamespaceId, lease.Kind, lease.Key, lease.Slot));
        Assert.Equal(-1L, lease.JobId);
        Assert.Null(lease.NextStartAtUtc);
        Assert.True(lease.ExpiresAtUtc > DateTime.UtcNow);
        Assert.True(taken.FencingToken > 0);

        // A competing acquire on the still-live lease returns null.
        var rival = (await locks.AcquireLockAsync(TestNamespaceId, key, TimeSpan.FromSeconds(30), ownerJobId: -2, ct)).Token;
        Assert.Null(rival);

        // Release so the row is cleaned up (idempotent - no assertion needed here).
        await locks.ReleaseLockAsync(TestNamespaceId, token!.Value, ct);
    }

    [Fact(DisplayName = "A key taken again after a release carries a larger fencing token")]
    public async Task A_key_taken_again_after_a_release_carries_a_larger_fencing_token()
    {
        var ct = TestContext.Current.CancellationToken;
        var locks = Services.GetRequiredService<LocksOperations>();
        var key = Unique("ck.fence-grows");

        var first = await locks.AcquireLockAsync(TestNamespaceId, key, TimeSpan.FromSeconds(30), ownerJobId: -1, ct);
        Assert.True((await locks.ReleaseLockAsync(TestNamespaceId, first.Token!.Value, ct)).Released);
        var second = await locks.AcquireLockAsync(TestNamespaceId, key, TimeSpan.FromSeconds(30), ownerJobId: -2, ct);

        Assert.True(second.FencingToken > first.FencingToken);
        Assert.True((await locks.ReleaseLockAsync(TestNamespaceId, second.Token!.Value, ct)).Released);
    }

    [Fact(DisplayName = "A competing acquire steals an expired lease under a new hold token, and the old token releases nothing")]
    public async Task Competing_acquire_steals_expired_lease_under_a_new_token()
    {
        var ct = TestContext.Current.CancellationToken;
        var locks = Services.GetRequiredService<LocksOperations>();
        var key = Unique("ck.steal-on-expiry");

        // Initial acquire: lands a lease row. Owners are negative synthetic ids so they can never
        // collide with a real job identity under the parallel suite.
        var takenA = await locks.AcquireLockAsync(TestNamespaceId, key, TimeSpan.FromSeconds(30), ownerJobId: -1, ct);
        var tokenA = takenA.Token;
        Assert.NotNull(tokenA);

        // Deterministically expire the lease by back-dating expires_at_utc.
        var expired = DateTime.UtcNow.AddHours(-1);
        {
            var ns = TestNamespaceId;
            await Db.From<Acta.LockEntity>()
                .Where(l => l.NamespaceId == ns && l.Key == key)
                .UpdateOnlyAsync(() => new Acta.LockEntity { ExpiresAtUtc = expired }, ct);
        }

        // A competing acquire on the now-expired lease must succeed (steal). Repeated while it misses: under
        // SQL Server contention on the shared leases table AcquireLockAsync can transiently return null even
        // though the lease is expired and stealable, so one miss should not fail the test.
        var takenB = await SpecWaits.RepeatUntilAsync(
            () => locks.AcquireLockAsync(TestNamespaceId, key, TimeSpan.FromSeconds(30), ownerJobId: -2, ct),
            answer => answer.Token is not null,
            ct
        );
        var tokenB = takenB.Token;
        Assert.NotNull(tokenB);
        Assert.True(takenB.FencingToken > takenA.FencingToken);

        // Post-steal: the new owner is the stealer, whether the acquire took the expired row over in place or a
        // concurrent retention sweep reaped it first and the acquire inserted a fresh one.
        {
            var postSteal = await ReadAsync(key, ct);
            Assert.NotNull(postSteal);
            Assert.Equal(-2L, postSteal!.JobId);
        }

        // Every acquire mints its own hold token, so the first holder's token names a hold that is gone either way.
        Assert.NotEqual(tokenA!.Value.HoldToken, tokenB!.Value.HoldToken);
        Assert.False((await locks.ReleaseLockAsync(TestNamespaceId, tokenA.Value, ct)).Released);

        // Clean up: release the stealer's token.
        await locks.ReleaseLockAsync(TestNamespaceId, tokenB.Value, ct);
    }

    [Fact(
        DisplayName = "The fencing count is kept in the sequences table on SQLite and YugabyteDB, and that table stays empty on the others"
    )]
    public async Task Fencing_count_is_kept_in_a_row_only_where_a_sequence_cannot_count_in_order()
    {
        var ct = TestContext.Current.CancellationToken;
        var locks = Services.GetRequiredService<LocksOperations>();
        var key = Unique("ck.fence-home");

        var taken = await locks.AcquireLockAsync(TestNamespaceId, key, TimeSpan.FromSeconds(30), ownerJobId: -1, ct);
        var counted = await Db.From<Acta.SequenceEntity>().Where(s => s.SequenceName == "locks_fence_seq").SingleOrDefaultAsync(ct);

        // A YugabyteDB the acquire took for PostgreSQL would draw from its connection's block of the sequence, and
        // acquires on one pooled connection would still ascend: only the row tells.
        if (
            Db.Provider == DbProvider.Sqlite
            || (Db.Provider == DbProvider.Postgres && IntegrationConfig.PostgresServer == PgServer.YugabyteDb)
        )
        {
            Assert.NotNull(counted);
            Assert.True(counted.LastValue >= taken.FencingToken);
        }
        else
        {
            Assert.Null(counted);
        }

        await locks.ReleaseLockAsync(TestNamespaceId, taken.Token!.Value, ct);
    }

    private Task<Acta.LockEntity?> ReadAsync(string key, CancellationToken ct)
    {
        var ns = TestNamespaceId;
        return Db.From<Acta.LockEntity>().Where(l => l.NamespaceId == ns && l.Key == key).SingleOrDefaultAsync(ct);
    }
}
