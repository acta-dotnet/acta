using System.Data.Common;
using System.Diagnostics;
using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acta.Tests.Conformance.Scenarios;

/// <summary>
/// The meter after a lock convoy. Every reservation on one meter serializes on the meter row, so a
/// flood of metered claims queues behind whichever call holds it. A call that waited in that queue
/// must judge its turn against the clock as it stands when it finally holds the row, not as it stood
/// when the call began: judged against a stale instant, every call the convoy delayed reads as due
/// and is admitted together the moment the lock frees, several times the contract in one second.
/// The million-job certification on SQL Server read 46 admissions in a second against a budget of 30
/// that way. PostgreSQL reads the transaction start as now, the same stale instant in principle; its
/// million run stayed at 21 and its previous routine stays inside the range here, so the fact
/// discriminates on SQL Server and holds the contract on both.
/// </summary>
[ConformanceSpec(
    "rate-limit.convoy",
    "A meter freed after a lock convoy admits its burst, not every queued call",
    Area = "Concurrency",
    Contract = "Reservations delayed behind a held bucket row are judged at the clock when the row frees, so the release admits the burst and books the rest."
)]
[Deploys("add-numbers")]
public sealed class RateLimitConvoySpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<RateLimitConvoySpec>>
{
    // The fact holds a meter row while fifty reservations wait on it, which would stall any spec that scans locks.
    protected override bool OwnSchema => true;

    private const int Burst = 10;
    private const int IntervalMilliseconds = 100;
    private const int GraceSeconds = 5;

    // Fifty calls spaced over the hold: a convoy is only a convoy when its calls began at different
    // instants, and the stale-clock reading admits about ten per second of that spread.
    private const int QueuedCalls = 50;
    private static readonly TimeSpan CallSpacing = TimeSpan.FromMilliseconds(50);

    [Fact(DisplayName = "Reservations queued behind a held bucket row are admitted at the burst when it frees, not all at once")]
    public async Task Queued_reservations_are_judged_at_the_clock_when_the_row_frees()
    {
        Assert.SkipWhen(
            Db.Provider == DbProvider.Sqlite,
            "SQLite serializes the whole batch under its single write lock and reads the clock inside it, so no call can queue with a stale instant."
        );
        var ct = TestContext.Current.CancellationToken;
        var locks = Services.GetRequiredService<LocksOperations>();
        var ns = Runtime.RegisteredNamespaceIds[TestNamespace];
        var key = Unique("convoy");

        // One reservation creates the meter row and the holder locks it. An idle meter lives one interval and any
        // spec's retention pass sweeps it after that, so a pair a sweep came between is repeated.
        await using var holder = await Db.OpenConnectionAsync(ct);
        var hold = await SpecWaits.RepeatUntilAsync<DbTransaction?>(
            async () =>
            {
                await locks.ReserveRateAsync(ns, key, 1, IntervalMilliseconds, Burst, GraceSeconds, ct);
                var transaction = await holder.BeginTransactionAsync(ct);
                await using var lockRow = holder.CreateCommand();
                lockRow.Transaction = transaction;
                var meter = "namespace_id = @n AND lock_kind_code = 30 AND lock_key = @k AND slot = 0";
                lockRow.CommandText =
                    Db.Provider == DbProvider.SqlServer
                        ? $"SELECT lock_key FROM {Db.Qualify("locks")} WITH (UPDLOCK, HOLDLOCK) WHERE {meter}"
                        : $"SELECT lock_key FROM {Db.Qualify("locks")} WHERE {meter} FOR UPDATE";
                var n = lockRow.CreateParameter();
                n.ParameterName = "@n";
                n.Value = ns;
                lockRow.Parameters.Add(n);
                var p = lockRow.CreateParameter();
                p.ParameterName = "@k";
                p.Value = key;
                lockRow.Parameters.Add(p);
                if (key.Equals(await lockRow.ExecuteScalarAsync(ct)))
                {
                    return transaction;
                }

                await transaction.DisposeAsync();
                return null;
            },
            held => held is not null,
            ct
        );
        Assert.NotNull(hold);
        await using var held = hold;

        // The convoy: each call blocks on the held row the instant it reaches the store.
        var queued = new List<Task<ReserveRateResponse>>(QueuedCalls);
        for (var i = 0; i < QueuedCalls; i++)
        {
            var jobId = 100 + i;
            queued.Add(Task.Run(() => locks.ReserveRateAsync(ns, key, jobId, IntervalMilliseconds, Burst, GraceSeconds, ct), ct));
            await Task.Delay(CallSpacing, ct);
        }

        var released = Stopwatch.StartNew();
        await hold.CommitAsync(ct);
        var results = await Task.WhenAll(queued);
        var drained = released.Elapsed;

        // Judged at the release instant, the meter admits its burst and books the rest a turn. The calls
        // execute serially after the release, so every interval the drain lasts brings one more turn due;
        // a slow runner drains slower and earns those turns fairly. The stale reading also admits
        // every turn the hold itself spanned, about twenty-five more than this bound.
        var turnsDuringDrain = (int)Math.Ceiling(drained.TotalMilliseconds / IntervalMilliseconds);
        var admitted = results.Count(r => r.Admitted);
        Assert.InRange(admitted, 1, Burst + turnsDuringDrain + 2);
        Assert.All(results.Where(r => !r.Admitted), r => Assert.True(r.WaitMilliseconds > 0));
    }
}
