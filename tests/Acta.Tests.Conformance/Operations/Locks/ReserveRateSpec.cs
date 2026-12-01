using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acta.Tests.Conformance.Operations.Locks;

/// <summary>
/// Conformance for <c>reserve_rate</c>, the GCRA meter behind a definition's rate limit, a cap on starts. Most facts
/// run a slow meter (one turn a minute) so every instant is exact, and read each fact from the answers and the rows
/// on the database's clock. A meter a fact moves by hand is one whose instants were ahead when it was created, so no
/// sweep can take it in between. The meter under real handlers and its sweep are specified in <c>RateLimitSpec</c>.
/// </summary>
[ConformanceSpec(
    "reserve-rate.meter",
    "A rate meter caps starts at its burst and then one per interval",
    Area = "Locks",
    Contract = "ReserveRate starts a job whose turn has come when the start state allows, books every other job a turn, and starts at most the burst at once."
)]
public sealed class ReserveRateSpec : ActaStorageTestBase<ConformanceFixture>
{
    private const int IntervalMilliseconds = 60_000;
    private const int Burst = 3;
    private const int GraceSeconds = RuntimeJobContext.RateReservationGraceSeconds;

    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(IntervalMilliseconds);
    private static readonly TimeSpan Lookback = (Burst - 1) * Interval;

    [Fact(DisplayName = "A new job on an idle meter starts at once, and the meter holds both instants one interval past the start")]
    public async Task New_job_on_an_idle_meter_starts_and_the_meter_holds_both_instants()
    {
        var ct = TestContext.Current.CancellationToken;
        var meter = Unique("rate.idle-start");
        var job = (await SeedJobsAsync(1, ct))[0];

        var started = await ReserveAsync(meter, job, ct);

        Assert.True(started.Admitted);
        Assert.Equal(0, started.WaitMilliseconds);
        var row = await ReadMeterAsync(meter, ct);
        Assert.NotNull(row);
        Assert.Equal(started.ResumeAtUtc + Interval, row.ExpiresAtUtc);
        Assert.Equal(started.ResumeAtUtc + Interval, row.NextStartAtUtc);
        Assert.Null(await ReadTurnAsync(meter, job, ct));
    }

    [Fact(DisplayName = "An idle meter starts exactly its burst back to back and books the next job one interval out")]
    public async Task Idle_meter_starts_its_burst_then_books_a_turn()
    {
        var ct = TestContext.Current.CancellationToken;
        var meter = Unique("rate.burst");
        var jobs = await SeedJobsAsync(Burst + 1, ct);

        foreach (var job in jobs.Take(Burst))
        {
            var admitted = await ReserveAsync(meter, job, ct);
            Assert.True(admitted.Admitted, $"job {job} of the burst was not admitted");
            Assert.Equal(0, admitted.WaitMilliseconds);
        }
        var booked = await ReserveAsync(meter, jobs[Burst], ct);

        Assert.False(booked.Admitted);
        Assert.InRange(booked.WaitMilliseconds, 1, IntervalMilliseconds);
        var turn = await ReadTurnAsync(meter, jobs[Burst], ct);
        Assert.NotNull(turn);
        Assert.Equal(booked.ResumeAtUtc, turn.ExpiresAtUtc.AddSeconds(-GraceSeconds));
        Assert.Equal(jobs[Burst], turn.JobId);
        Assert.Null(turn.NextStartAtUtc);

        // Neither row is a hold, so neither carries a token anything could extend or release.
        Assert.Equal(Guid.Empty, turn.HoldToken);
        Assert.Equal(Guid.Empty, (await ReadMeterAsync(meter, ct))?.HoldToken);
    }

    [Fact(DisplayName = "An early job asking again gets the same turn without a charge, so the next job queues one interval behind it")]
    public async Task Early_job_is_not_charged_twice()
    {
        var ct = TestContext.Current.CancellationToken;
        var meter = Unique("rate.early");
        var jobs = await SeedJobsAsync(Burst + 2, ct);
        await DrainBurstAsync(meter, jobs, ct);
        var booked = await ReserveAsync(meter, jobs[Burst], ct);
        var before = await ReadMeterAsync(meter, ct);

        var again = await ReserveAsync(meter, jobs[Burst], ct);

        Assert.False(again.Admitted);
        Assert.Equal(booked.ResumeAtUtc, again.ResumeAtUtc);
        Assert.InRange(again.WaitMilliseconds, 1, booked.WaitMilliseconds);
        var after = await ReadMeterAsync(meter, ct);
        Assert.Equal((before?.ExpiresAtUtc, before?.NextStartAtUtc), (after?.ExpiresAtUtc, after?.NextStartAtUtc));

        var next = await ReserveAsync(meter, jobs[Burst + 1], ct);
        Assert.False(next.Admitted);
        Assert.Equal(booked.ResumeAtUtc + Interval, next.ResumeAtUtc);
    }

    [Fact(DisplayName = "While a booked turn is still ahead, a new job takes a later turn even when the start state allows a start")]
    public async Task New_job_queues_behind_a_booked_turn_although_a_start_is_allowed()
    {
        var ct = TestContext.Current.CancellationToken;
        var meter = Unique("rate.queue");
        var jobs = await SeedJobsAsync(2, ct);
        await CreateMeterAsync(meter, jobs[0], ct);
        // Bookings run ten minutes ahead while the start state allows a start now: only a booked turn stands in the way.
        await SetMeterAsync(meter, TimeSpan.FromMinutes(10), TimeSpan.FromHours(-1), ct);
        var before = await ReadMeterAsync(meter, ct);
        Assert.NotNull(before);

        var queued = await ReserveAsync(meter, jobs[1], ct);

        Assert.False(queued.Admitted);
        Assert.Equal(before.ExpiresAtUtc - Lookback, queued.ResumeAtUtc);
        Assert.True(queued.WaitMilliseconds > 0);
        Assert.Equal(queued.ResumeAtUtc, (await ReadTurnAsync(meter, jobs[1], ct))?.ExpiresAtUtc.AddSeconds(-GraceSeconds));
        var after = await ReadMeterAsync(meter, ct);
        Assert.Equal(before.ExpiresAtUtc + Interval, after?.ExpiresAtUtc);
        Assert.Equal(before.NextStartAtUtc, after?.NextStartAtUtc);
    }

    [Fact(
        DisplayName = "A due turn the start state refuses moves to the instant the start state allows, the booking state stays, and it starts when asked then"
    )]
    public async Task Due_turn_refused_at_the_start_waits_for_the_start_state()
    {
        var ct = TestContext.Current.CancellationToken;
        var meter = Unique("rate.refused");
        var jobs = await SeedJobsAsync(Burst + 1, ct);
        var waiting = jobs[Burst];
        // The burst is spent, so the start state refuses a start for one more interval; the turn is due five minutes ago.
        await DrainBurstAsync(meter, jobs, ct);
        await StageTurnAsync(meter, waiting, TimeSpan.FromMinutes(-5), ct);
        var before = await ReadMeterAsync(meter, ct);
        Assert.NotNull(before);

        var refused = await ReserveAsync(meter, waiting, ct);

        Assert.False(refused.Admitted);
        Assert.Equal(before.NextStartAtUtc - Lookback, refused.ResumeAtUtc);
        Assert.True(refused.WaitMilliseconds > 0);
        Assert.Equal(refused.ResumeAtUtc, (await ReadTurnAsync(meter, waiting, ct))?.ExpiresAtUtc.AddSeconds(-GraceSeconds));
        var after = await ReadMeterAsync(meter, ct);
        Assert.Equal(before.ExpiresAtUtc, after?.ExpiresAtUtc);
        Assert.Equal(before.NextStartAtUtc, after?.NextStartAtUtc);

        // The meter and the turn are moved back together until the turn is a millisecond past the database's now, as
        // that much waiting would leave them: asked then, the job starts.
        var shift = refused.ResumeAtUtc - (await Clock.GetUtcNowToTheMillisecondAsync(ct)) + TimeSpan.FromMilliseconds(1);
        var (booking, nextStart) = (before.ExpiresAtUtc - shift, before.NextStartAtUtc!.Value - shift);
        var turnExpires = refused.ResumeAtUtc.AddSeconds(GraceSeconds) - shift;
        Assert.Equal(
            1,
            await MeterRow(meter).UpdateOnlyAsync(() => new Acta.LockEntity { ExpiresAtUtc = booking, NextStartAtUtc = nextStart }, ct)
        );
        Assert.Equal(1, await TurnRow(meter, waiting).UpdateOnlyAsync(() => new Acta.LockEntity { ExpiresAtUtc = turnExpires }, ct));

        var started = await ReserveAsync(meter, waiting, ct);

        Assert.True(started.Admitted);
        Assert.Null(await ReadTurnAsync(meter, waiting, ct));
        // The start state was still ahead of now, a burst's lookback ahead, so the start moved it one interval on from there.
        var moved = await ReadMeterAsync(meter, ct);
        Assert.Equal(booking, moved?.ExpiresAtUtc);
        Assert.Equal(nextStart + Interval, moved?.NextStartAtUtc);
    }

    [Fact(
        DisplayName = "A strict meter starts no two jobs closer than its interval, each start moving the start state one interval past it"
    )]
    public async Task Strict_meter_spaces_every_start_by_its_interval()
    {
        const int strictIntervalMilliseconds = 100;
        var strictInterval = TimeSpan.FromMilliseconds(strictIntervalMilliseconds);
        var ct = TestContext.Current.CancellationToken;
        var meter = Unique("rate.strict");
        var jobs = await SeedJobsAsync(4, ct);
        Task<ReserveRateResponse> Strict(long job) =>
            Locks.ReserveRateAsync(TestNamespaceId, meter, job, strictIntervalMilliseconds, 1, GraceSeconds, ct);

        // Every job asks once, so the jobs behind the first queue one interval apart. How many of those asks already
        // start depends on how long the server takes to answer, so nothing is judged on it: on a slow one a job's first
        // ask can come after its turn. The first job meets an idle meter and always starts.
        var answers = new List<ReserveRateResponse>();
        foreach (var job in jobs)
        {
            answers.Add(await Strict(job));
        }
        Assert.True(answers[0].Admitted);
        var starts = answers.Where(answer => answer.Admitted).Select(answer => answer.ResumeAtUtc).ToList();

        // Each job still waiting is asked again until it starts, as its re-arm would ask; an ask before its turn is
        // answered with the same turn and moves nothing. A start answers its own instant and moves the start state one
        // interval past it. The meter row can be swept once both its instants are past, which equals a missing meter, so
        // a row read after that proves nothing and is skipped.
        foreach (var job in jobs.Where((_, i) => !answers[i].Admitted))
        {
            var started = await SpecWaits.RepeatUntilAsync(() => Strict(job), answer => answer.Admitted, ct);
            Assert.True(started.Admitted, $"job {job} never started");
            if (await ReadMeterAsync(meter, ct) is { } row)
            {
                Assert.Equal(started.ResumeAtUtc + strictInterval, row.NextStartAtUtc);
            }
            starts.Add(started.ResumeAtUtc);
        }

        Assert.All(starts.Zip(starts.Skip(1)), pair =>
            Assert.True(pair.Second - pair.First >= strictInterval, $"{pair.First:O} -> {pair.Second:O}")
        );
    }

    [Fact(DisplayName = "A meter idle past both its instants starts a whole burst again")]
    public async Task Idle_meter_refills_its_burst()
    {
        var ct = TestContext.Current.CancellationToken;
        var meter = Unique("rate.idle");
        var jobs = await SeedJobsAsync(2 * Burst + 2, ct);
        await DrainBurstAsync(meter, jobs, ct);
        Assert.False((await ReserveAsync(meter, jobs[Burst], ct)).Admitted);

        // Back-dated as an hour of idleness would leave it; the expiry sweep may also take it, which is the same meter.
        await SetMeterAsync(meter, TimeSpan.FromHours(-1), TimeSpan.FromHours(-1), ct, mayBeSwept: true);

        foreach (var job in jobs.Skip(Burst + 1).Take(Burst))
        {
            Assert.True((await ReserveAsync(meter, job, ct)).Admitted, $"job {job} of the refilled burst was not admitted");
        }
        Assert.False((await ReserveAsync(meter, jobs[^1], ct)).Admitted);
    }

    private LocksOperations Locks => Services.GetRequiredService<LocksOperations>();

    private IActaClock Clock => Services.GetRequiredService<IActaClock>();

    private Task<ReserveRateResponse> ReserveAsync(string meter, long jobId, CancellationToken ct) =>
        Locks.ReserveRateAsync(TestNamespaceId, meter, jobId, IntervalMilliseconds, Burst, GraceSeconds, ct);

    /// <summary>Jobs of the test's namespace, for the meter to record; their ids come from the database.</summary>
    private async Task<List<long>> SeedJobsAsync(int count, CancellationToken ct)
    {
        var definition = await Seeder.SeedJobDefinitionAsync(TestNamespaceId, ct: ct);
        var jobs = new List<long>(count);
        for (var i = 0; i < count; i++)
        {
            jobs.Add((await Seeder.SeedJobAsync(TestNamespaceId, definition, ct: ct)).JobId);
        }
        return jobs;
    }

    private async Task DrainBurstAsync(string meter, IReadOnlyList<long> jobs, CancellationToken ct)
    {
        foreach (var job in jobs.Take(Burst))
        {
            Assert.True((await ReserveAsync(meter, job, ct)).Admitted);
        }
    }

    /// <summary>A new meter, created by a strict ten-minute start, so both its instants are ten minutes ahead.</summary>
    private async Task CreateMeterAsync(string meter, long jobId, CancellationToken ct) =>
        Assert.True((await Locks.ReserveRateAsync(TestNamespaceId, meter, jobId, 600_000, 1, GraceSeconds, ct)).Admitted);

    /// <summary>
    /// Puts the meter's booking state and start state at the given offsets from the database's now. A meter whose
    /// instants were behind may be swept first, which <paramref name="mayBeSwept"/> allows.
    /// </summary>
    private async Task SetMeterAsync(string meter, TimeSpan booking, TimeSpan nextStart, CancellationToken ct, bool mayBeSwept = false)
    {
        var now = await Clock.GetUtcNowToTheMillisecondAsync(ct);
        var (bookingAt, nextStartAt) = (now + booking, now + nextStart);
        var updated = await MeterRow(meter)
            .UpdateOnlyAsync(() => new Acta.LockEntity { ExpiresAtUtc = bookingAt, NextStartAtUtc = nextStartAt }, ct);
        Assert.True(updated == 1 || mayBeSwept, "the meter was gone before its instants were set");
    }

    /// <summary>
    /// Books <paramref name="jobId"/> a turn on a meter whose booking state is ahead, then stamps it <paramref name="age"/>
    /// from the database's now in the stored form (the turn plus the grace), and returns the turn.
    /// </summary>
    private async Task<DateTime> StageTurnAsync(string meter, long jobId, TimeSpan age, CancellationToken ct)
    {
        Assert.False((await ReserveAsync(meter, jobId, ct)).Admitted);
        var turn = (await Clock.GetUtcNowToTheMillisecondAsync(ct)) + age;
        var expires = turn.AddSeconds(GraceSeconds);
        Assert.Equal(1, await TurnRow(meter, jobId).UpdateOnlyAsync(() => new Acta.LockEntity { ExpiresAtUtc = expires }, ct));
        return turn;
    }

    private DbFrom<Acta.LockEntity> MeterRow(string meter) => Row(LockKindCode.Rate, meter, 0);

    private DbFrom<Acta.LockEntity> TurnRow(string meter, long jobId) => Row(LockKindCode.Turn, meter, jobId);

    private DbFrom<Acta.LockEntity> Row(LockKindCode kind, string meter, long slot)
    {
        var ns = TestNamespaceId;
        return Db.From<Acta.LockEntity>().Where(l => l.NamespaceId == ns && l.Kind == kind && l.Key == meter && l.Slot == slot);
    }

    private Task<Acta.LockEntity?> ReadMeterAsync(string meter, CancellationToken ct) => MeterRow(meter).SingleOrDefaultAsync(ct);

    private Task<Acta.LockEntity?> ReadTurnAsync(string meter, long jobId, CancellationToken ct) =>
        TurnRow(meter, jobId).SingleOrDefaultAsync(ct);
}
