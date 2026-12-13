using System.Collections.Immutable;
using System.Diagnostics;
using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using TestJobs;
using Xunit;
using RateSpec = Acta.RateLimitSpec;

namespace Acta.Tests.Conformance.Scenarios;

/// <summary>
/// Per-definition rate-limit spec. The meter is a rate row of <c>locks</c> named for the rate name, holding the
/// booking state that hands each new job its turn and the start state that caps starts; a job that may not start
/// yet keeps a turn row, its slot the job's id. The attempt sleeps a turn inside the next quarter second out in
/// process and re-arms at the exact instant for a farther one, so a backlog drains at the rate with no re-race. A
/// due turn stays due until it starts. Neither row is a hold: nothing extends or releases them, and the expiry sweep
/// collects them once their instants are past.
/// </summary>
[ConformanceSpec(
    "rate-limit.meter",
    "A definition's rate limit admits at the rate and books every early job a turn",
    Area = "Concurrency",
    Contract = "A rate name admits its burst at once and then one per interval, booking each early job a turn it waits for or returns to."
)]
[Deploys("charge", "rate-and-slot-probe", "rate-limited-probe", "rate-shared-left", "rate-shared-right", "stripe")]
public sealed class RateLimitSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<RateLimitSpec>>
{
    private const int Burst = 10;
    private const int IntervalMilliseconds = 100;

    // The grace a booked turn gets past its instant before the sweep may take it. Production passes a
    // fixed fifteen minutes; a spec picks its own so it can stage a turn at a chosen age.
    private const int GraceSeconds = 30;

    // A strict meter at one start each ten minutes, the reservation that creates a meter a spec stages.
    private const int StagingIntervalMilliseconds = 600_000;

    [Fact(DisplayName = "A fresh meter admits its burst at once and then one per interval")]
    public async Task A_fresh_meter_admits_its_burst_at_once_and_then_one_per_interval()
    {
        var ct = TestContext.Current.CancellationToken;
        var bucket = Unique("rl-burst");

        var clock = Stopwatch.StartNew();
        for (var i = 0; i < Burst; i++)
        {
            var admitted = await ReserveAsync(bucket, jobId: 1000 + i, ct);
            Assert.True(admitted.Admitted, $"request {i} of the burst was denied");
        }

        // The burst is spent, so the next request is the first to wait, and it waits one interval. The
        // meter refills one turn per interval, though, so on a slow database (a shared CI server queuing
        // the first reserves of a fresh bucket behind other classes) the burst itself can take longer
        // than an interval and leave a turn free: the eleventh request is then admitted on its own turn. The
        // claim measured here is the rate: past the burst, the meter admits at most the turns the
        // elapsed time could have refilled, and the first denial books a turn ahead of now.
        // A database whose every round trip outlasts an interval refills a turn per request and never
        // denies, so the loop is bounded by the clock, not by a count.
        var admittedPastBurst = 0;
        ReserveRateResponse? denied = null;
        var deniedAt = DateTime.MinValue;
        while (clock.Elapsed < TimeSpan.FromSeconds(2))
        {
            var sentAt = await Database.GetUtcNowAsync(ct);
            var next = await ReserveAsync(bucket, jobId: 1099 + admittedPastBurst, ct);
            if (!next.Admitted)
            {
                denied = next;
                deniedAt = sentAt;
                break;
            }
            admittedPastBurst++;
        }

        // One interval of slack for the request that lands on the refill boundary.
        var refilled = (int)(clock.Elapsed.TotalMilliseconds / IntervalMilliseconds) + 1;
        Assert.True(
            admittedPastBurst <= refilled,
            $"{admittedPastBurst} request(s) past the burst were admitted, but at most {refilled} turn(s) could have refilled in {clock.Elapsed.TotalMilliseconds:0}ms"
        );
        // The denial books a turn ahead of the database clock while the SQL runs, so the turn is measured
        // against that clock read just before the request was sent: on a busy runner the round trip back
        // can outlast the turn's lead, and "now" after the call would fail a correct booking.
        if (denied is { } booked)
        {
            Assert.True(
                booked.ResumeAtUtc > deniedAt,
                $"the reserved turn {booked.ResumeAtUtc:O} is not ahead of the request sent at {deniedAt:O}"
            );
        }
    }

    [Fact(DisplayName = "A booked turn is handed back unchanged until it arrives, and the meter stays put")]
    public async Task A_booked_turn_is_handed_back_unchanged_until_it_arrives()
    {
        const long jobId = 1200;
        var ct = TestContext.Current.CancellationToken;
        var meter = Unique("rl-booked");

        // Parked thirty days ahead so the first request has to wait, and so the row stays well clear of
        // any concurrent sweep in this shared database: a charge below must be the only thing that
        // moves it.
        await ParkMeterAsync(meter, TimeSpan.FromDays(30), 1201, ct);

        var booked = await ReserveAsync(meter, jobId, ct);
        Assert.False(booked.Admitted);
        var meterAfterBooking = await BookingAsync(meter, ct);

        // A second ask before the turn arrives - a worker that restarted, or a claim that ran early -
        // gets the same instant and must not charge the meter again.
        var again = await ReserveAsync(meter, jobId, ct);
        Assert.False(again.Admitted);
        Assert.Equal(booked.ResumeAtUtc, again.ResumeAtUtc);
        Assert.Equal(meterAfterBooking, await BookingAsync(meter, ct));

        // The wait is the turn minus the store's own now, so the runner never subtracts a host reading
        // from a database one; parked thirty days ahead, it reads about thirty days, past int.MaxValue,
        // which a backlog on a slow meter can reach and a 32-bit wait would overflow.
        Assert.InRange(booked.WaitMilliseconds, 29L * 86_400_000, 30L * 86_400_000);
        Assert.True(booked.WaitMilliseconds > int.MaxValue);
        Assert.InRange(again.WaitMilliseconds, 1, booked.WaitMilliseconds);
    }

    [Fact(DisplayName = "A due turn starts however late it returns, is spent, and never moves the booking state")]
    public async Task A_due_turn_starts_however_late_and_never_moves_the_booking_state()
    {
        const long jobId = 1410;
        var ct = TestContext.Current.CancellationToken;
        var meter = Unique("rl-late");

        // Bookings stay minutes ahead, so a start below can only come from the turn, and the start state allows one.
        // Five seconds late, far past any claim-path pickup: a due turn stays due until it starts or its row expires.
        await ParkMeterAsync(meter, TimeSpan.FromMinutes(5), 1401, ct);
        await StageTurnAsync(meter, jobId, TimeSpan.FromSeconds(-5), ct);
        await SetMeterAsync(meter, TimeSpan.FromMinutes(5), TimeSpan.FromHours(-1), ct);
        var booking = await BookingAsync(meter, ct);

        var started = await ReserveAsync(meter, jobId, ct);

        // The meter counted this job when it gave it the turn; charging the booking again would meter it twice.
        Assert.True(started.Admitted);
        Assert.Equal(0, started.WaitMilliseconds);
        Assert.Equal(booking, await BookingAsync(meter, ct));
        Assert.Equal(started.ResumeAtUtc.AddMilliseconds(IntervalMilliseconds), (await ReadMeterAsync(meter, ct))?.NextStartAtUtc);
        Assert.Null(await ReadTurnAsync(meter, jobId, ct));
    }

    [Fact(DisplayName = "A backlog of due turns starts at most one burst at once")]
    public async Task A_backlog_of_due_turns_starts_at_most_one_burst_at_once()
    {
        const int waiting = Burst + 20;
        var ct = TestContext.Current.CancellationToken;
        var meter = Unique("rl-catchup");

        // Every one of them holds a turn that passed while the fleet was busy, on a meter that has since gone idle.
        // A rule that started every due turn would start all of them in the same instant.
        await ParkMeterAsync(meter, TimeSpan.FromMinutes(5), 1459, ct);
        for (var i = 0; i < waiting; i++)
        {
            await StageTurnAsync(meter, 1460 + i, TimeSpan.FromSeconds(-5), ct);
        }
        await SetMeterAsync(meter, TimeSpan.FromHours(-1), TimeSpan.FromHours(-1), ct);

        var admitted = 0;
        var started = DateTime.UtcNow;
        for (var i = 0; i < waiting; i++)
        {
            if ((await ReserveAsync(meter, 1460 + i, ct)).Admitted)
            {
                admitted++;
            }
            else
            {
                // A refused due turn keeps a turn row, at the instant the start state next allows.
                Assert.NotNull(await ReadTurnAsync(meter, 1460 + i, ct));
            }
        }
        var window = DateTime.UtcNow - started;

        // The start state allows an idle meter's burst plus whatever the rate earned while the round trips ran, one
        // boundary either way, and nothing like all of them.
        var earned = (int)(window.TotalMilliseconds / IntervalMilliseconds);
        Assert.InRange(admitted, Burst, Burst + earned + 1);
    }

    [Fact(DisplayName = "A booked turn outlives the lock expiry sweep until its grace runs out")]
    public async Task A_booked_turn_outlives_the_lock_expiry_sweep_until_its_grace_runs_out()
    {
        const long jobId = 1480;
        var ct = TestContext.Current.CancellationToken;
        var bucket = Unique("rl-grace");

        // A turn whose instant has already gone by but whose grace has not: the row a job that is
        // late but still alive is coming back for. Staged with the grace a real job gets, so the sweep
        // reaches the row only after a stall longer than any guard in the suite.
        await ParkMeterAsync(bucket, TimeSpan.FromMinutes(5), 1481, ct);
        await StageTurnAsync(bucket, jobId, TimeSpan.FromSeconds(-1), RuntimeJobContext.RateReservationGraceSeconds, ct);
        var staged = await ReadTurnAsync(bucket, jobId, ct);

        await PurgeAsync(ct);

        // Untouched. The sweep reads expires_at_utc, which sits a grace past the turn precisely so a
        // job that is late but still inside its lease keeps the place the meter gave it.
        Assert.Equal(staged?.ExpiresAtUtc, (await ReadTurnAsync(bucket, jobId, ct))?.ExpiresAtUtc);
    }

    [Fact(DisplayName = "An unspent turn is collected by the lock expiry sweep")]
    public async Task An_unspent_turn_is_collected_by_the_lock_expiry_sweep()
    {
        const long jobId = 1500;
        var ct = TestContext.Current.CancellationToken;
        var bucket = Unique("rl-swept");

        // A cancelled or reclaimed job leaves its turn behind. Past its grace as well as its instant,
        // so no live job can still be coming back for it and it is ordinary garbage.
        await ParkMeterAsync(bucket, TimeSpan.FromMinutes(5), 1501, ct);
        await StageTurnAsync(bucket, jobId, TimeSpan.FromSeconds(-GraceSeconds - 1), ct);

        await RetentionTestOps.PurgeUntilAsync(
            Services,
            NamespaceId,
            retentionDays: 3650,
            batchSize: 500,
            maxIterations: 20,
            async () => await ReadTurnAsync(bucket, jobId, ct) is null,
            ct
        );

        Assert.Null(await ReadTurnAsync(bucket, jobId, ct));
    }

    [Fact(DisplayName = "A backlog drains at the declared rate with one re-arm per denied job")]
    public async Task A_backlog_drains_at_the_declared_rate_with_one_re_arm_per_denied_job()
    {
        const int jobs = 30;
        const int workers = 3;
        var ct = TestContext.Current.CancellationToken;

        RateLimitProbes.Reset(TestNamespace);
        var ids = new List<long>(jobs);
        for (var i = 0; i < jobs; i++)
        {
            var enqueued = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "rate-limited-probe", JobPayload.None), ct);
            ids.Add(enqueued.JobId);
        }

        await DriveUntilCompletedAsync(jobs, workers, ct);

        var admitted = RateLimitProbes.AdmittedAt(TestNamespace);
        Assert.Equal(jobs, admitted.Count);

        // The meter really throttled: everything past the burst waits its interval, so the last turn the meter
        // hands out lies that many intervals past its first charge however many workers push on it. The window
        // runs between the handlers' own stamps, taken in process a hop after each admission and on one clock,
        // so it excludes the drive's start-up and the completion writes and is read with a tolerance for that hop.
        const double admissionHopSeconds = 0.25;
        var window = (admitted[^1] - admitted[0]).TotalSeconds;
        var floorSeconds = ((jobs - Burst) * IntervalMilliseconds / 1000.0) - admissionHopSeconds;
        Assert.True(window >= floorSeconds, $"the drain took {window:F3}s, faster than the {floorSeconds:F3}s the rate allows");

        // Re-arms scale with the size of the backlog, not with how long it waits: each denied job books
        // a turn and comes back for it, where a design that re-raced the meter would bounce every
        // waiting job on every poll and land in the hundreds. Only the ceiling is asserted, and loosely.
        // There is no floor because this suite shares a loaded box: when the drivers claim more slowly
        // than the rate admits, the meter is already caught up by the time a job asks and nothing is
        // booked at all. The booking itself is pinned deterministically by the store-level facts above
        // and by the rate-denial fact below.
        var rearms = 0;
        foreach (var id in ids)
        {
            rearms += await CountRateLimitedAsync(id, ct);
        }
        Assert.True(rearms <= jobs * 3, $"{rearms} re-arms for {jobs} jobs reads as a re-race rather than one booking each");
    }

    [Fact(DisplayName = "Two definitions on one rate name meter from one meter")]
    public async Task Two_definitions_on_one_rate_name_meter_from_one_bucket()
    {
        var ct = TestContext.Current.CancellationToken;

        // Stage the shared meter minutes ahead. Neither definition has spent anything of its own, so
        // each is denied only if it really reads this meter rather than one under its own name.
        await ParkMeterAsync(Meter(RateLimitProbes.SharedKey), TimeSpan.FromMinutes(5), 1700, ct);

        foreach (var name in new[] { "rate-shared-left", "rate-shared-right" })
        {
            var enqueued = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, name, JobPayload.None), ct);

            Assert.Equal(RunOnceStatus.Rearmed, await Runtime.RunOnceAsync(enqueued, ct));
            Assert.Equal(
                EventReason.RateLimited,
                EventDetail(await ReadLatestEventAsync(enqueued.JobId, EventCode.JobRescheduled, ct), "reason")
            );

            // Each waiting job books its turn on the shared meter, under the shared key.
            Assert.NotNull(await ReadTurnAsync(Meter(RateLimitProbes.SharedKey), enqueued.JobId, ct));
            Assert.Null(await ReadMeterAsync(Meter(name), ct));
        }
    }

    [Fact(DisplayName = "Definitions that share a rate name must declare the same rate")]
    public async Task Definitions_that_share_a_rate_name_must_declare_the_same_rate()
    {
        var ct = TestContext.Current.CancellationToken;
        var handler = Services.GetRequiredService<RegisterDefinitionsHandler>();

        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            handler.HandleAsync(
                new RegisterDefinitionsCommand(
                    NamespaceId,
                    [Descriptor("rl-mismatch-left", "10/s"), Descriptor("rl-mismatch-right", "5/s")],
                    [],
                    "test",
                    new JobsOptions().Retention
                ),
                ct
            )
        );

        Assert.Contains("rl-mismatch-left", ex.Message, StringComparison.Ordinal);
        Assert.Contains("rl-mismatch-right", ex.Message, StringComparison.Ordinal);
    }

    [Fact(DisplayName = "An override on one participant of a shared meter lands on every other participant")]
    public async Task An_override_on_one_participant_lands_on_every_other_participant()
    {
        var ct = TestContext.Current.CancellationToken;
        var left = await Definitions.GetAsync(TestNamespace, "rate-shared-left", ct);
        Assert.NotNull(left);

        var outcome = await Definitions.UpdateOverridesAsync(
            TestNamespace,
            "rate-shared-left",
            left.Version,
            new DefinitionPolicyOverrides(RateLimit: "1/s"),
            ct: ct
        );
        Assert.Equal(ControlAction.Applied, outcome.Action);

        // Nobody asked "rate-shared-right" for anything, yet it carries the same override: it shares
        // the meter "rate-shared-left" just retuned.
        var right = await Definitions.GetAsync(TestNamespace, "rate-shared-right", ct);
        Assert.Equal("1/s", right?.Overrides.RateLimit);
        Assert.Equal("1/s", right?.RateLimitEffective);

        var leftAfter = await Definitions.GetAsync(TestNamespace, "rate-shared-left", ct);
        Assert.Equal("1/s", leftAfter?.Overrides.RateLimit);
    }

    [Fact(DisplayName = "Clearing the override on one participant clears it on every other participant")]
    public async Task Clearing_the_override_on_one_participant_clears_it_on_every_other_participant()
    {
        var ct = TestContext.Current.CancellationToken;
        var left = await Definitions.GetAsync(TestNamespace, "rate-shared-left", ct);
        Assert.NotNull(left);
        var set = await Definitions.UpdateOverridesAsync(
            TestNamespace,
            "rate-shared-left",
            left.Version,
            new DefinitionPolicyOverrides(RateLimit: "1/s"),
            ct: ct
        );
        Assert.Equal(ControlAction.Applied, set.Action);

        var leftOverridden = await Definitions.GetAsync(TestNamespace, "rate-shared-left", ct);
        Assert.NotNull(leftOverridden);
        var cleared = await Definitions.UpdateOverridesAsync(
            TestNamespace,
            "rate-shared-left",
            leftOverridden.Version,
            new DefinitionPolicyOverrides(RateLimit: null),
            ct: ct
        );
        Assert.Equal(ControlAction.Applied, cleared.Action);

        // The clear reached "rate-shared-right" too: the meter falls back to what both of them declare.
        var right = await Definitions.GetAsync(TestNamespace, "rate-shared-right", ct);
        Assert.Null(right?.Overrides.RateLimit);
        Assert.Equal(RateLimitProbes.SharedRate, right?.RateLimitEffective);
    }

    [Fact(DisplayName = "Overriding a meter's own-name definition, which declares no rate, still lands on the sibling that declares one")]
    public async Task Overriding_the_meters_own_name_definition_lands_on_the_declared_sibling()
    {
        var ct = TestContext.Current.CancellationToken;
        var stripe = await Definitions.GetAsync(TestNamespace, "stripe", ct);
        Assert.NotNull(stripe);

        var outcome = await Definitions.UpdateOverridesAsync(
            TestNamespace,
            "stripe",
            stripe.Version,
            new DefinitionPolicyOverrides(RateLimit: "1/s"),
            ct: ct
        );
        Assert.Equal(ControlAction.Applied, outcome.Action);

        // "stripe" declares no rate of its own, yet it names the meter "charge" spends from: the
        // override still reaches "charge", the meter's only declared participant.
        var charge = await Definitions.GetAsync(TestNamespace, "charge", ct);
        Assert.Equal("1/s", charge?.Overrides.RateLimit);
        Assert.Equal("1/s", charge?.RateLimitEffective);
    }

    [Fact(DisplayName = "Clearing the override on a meter's own-name definition clears it on the declared sibling too")]
    public async Task Clearing_the_override_on_the_meters_own_name_definition_clears_the_declared_sibling_too()
    {
        var ct = TestContext.Current.CancellationToken;
        var stripe = await Definitions.GetAsync(TestNamespace, "stripe", ct);
        Assert.NotNull(stripe);
        var set = await Definitions.UpdateOverridesAsync(
            TestNamespace,
            "stripe",
            stripe.Version,
            new DefinitionPolicyOverrides(RateLimit: "1/s"),
            ct: ct
        );
        Assert.Equal(ControlAction.Applied, set.Action);

        var stripeOverridden = await Definitions.GetAsync(TestNamespace, "stripe", ct);
        Assert.NotNull(stripeOverridden);
        var cleared = await Definitions.UpdateOverridesAsync(
            TestNamespace,
            "stripe",
            stripeOverridden.Version,
            new DefinitionPolicyOverrides(RateLimit: null),
            ct: ct
        );
        Assert.Equal(ControlAction.Applied, cleared.Action);

        var charge = await Definitions.GetAsync(TestNamespace, "charge", ct);
        Assert.Null(charge?.Overrides.RateLimit);
        Assert.Equal(RateLimitProbes.ChargeRate, charge?.RateLimitEffective);
    }

    [Fact(DisplayName = "An edit that leaves a rateless definition rateless keeps the override of the meter named like it")]
    public async Task An_edit_of_a_rateless_definition_keeps_the_override_of_the_meter_named_like_it()
    {
        var ct = TestContext.Current.CancellationToken;
        var charge = await Definitions.GetAsync(TestNamespace, "charge", ct);
        Assert.NotNull(charge);
        var set = await Definitions.UpdateOverridesAsync(
            TestNamespace,
            "charge",
            charge.Version,
            new DefinitionPolicyOverrides(RateLimit: "1/s"),
            ct: ct
        );
        Assert.Equal(ControlAction.Applied, set.Action);

        // "stripe" declares no rate and carries no override, so it is not on the meter that has its name: an edit of
        // its description writes nothing to "charge".
        var stripe = await Definitions.GetAsync(TestNamespace, "stripe", ct);
        Assert.NotNull(stripe);
        Assert.Null(stripe.Overrides.RateLimit);
        var described = await Definitions.UpdateOverridesAsync(
            TestNamespace,
            "stripe",
            stripe.Version,
            new DefinitionPolicyOverrides(Description: "card payments"),
            ct: ct
        );
        Assert.Equal(ControlAction.Applied, described.Action);

        var chargeAfter = await Definitions.GetAsync(TestNamespace, "charge", ct);
        Assert.Equal("1/s", chargeAfter?.Overrides.RateLimit);
        Assert.Equal(set.Version, chargeAfter?.Version);
    }

    [Fact(DisplayName = "A definition metered on its own name is unaffected by a shared meter's override")]
    public async Task A_definition_on_its_own_meter_is_unaffected_by_a_shared_meters_override()
    {
        var ct = TestContext.Current.CancellationToken;
        var left = await Definitions.GetAsync(TestNamespace, "rate-shared-left", ct);
        Assert.NotNull(left);

        var outcome = await Definitions.UpdateOverridesAsync(
            TestNamespace,
            "rate-shared-left",
            left.Version,
            new DefinitionPolicyOverrides(RateLimit: "1/s"),
            ct: ct
        );
        Assert.Equal(ControlAction.Applied, outcome.Action);

        // "rate-limited-probe" meters on its own name, nothing like "shared-meter", so it never sees it.
        var solo = await Definitions.GetAsync(TestNamespace, "rate-limited-probe", ct);
        Assert.Null(solo?.Overrides.RateLimit);
        Assert.Equal(RateLimitProbes.Rate, solo?.RateLimitEffective);
    }

    [Fact(DisplayName = "A rate denial hands the concurrency slot back and takes one again on the turn")]
    public async Task A_rate_denial_hands_the_concurrency_slot_back_and_takes_one_again_on_the_turn()
    {
        var ct = TestContext.Current.CancellationToken;
        const string meter = "rate-and-slot-probe";

        // Stage the meter well ahead of now rather than spending its burst, so the denial is a fact
        // about admission and not about how fast this machine got from the spend to the claim.
        await ParkMeterAsync(meter, TimeSpan.FromMinutes(5), ownerJobId: 1600, ct);

        RateLimitProbes.Reset(TestNamespace);
        var enqueued = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "rate-and-slot-probe", JobPayload.None), ct);

        Assert.Equal(RunOnceStatus.Rearmed, await Runtime.RunOnceAsync(enqueued, ct));
        var bounce = await ReadLatestEventAsync(enqueued.JobId, EventCode.JobRescheduled, ct);
        Assert.Equal(EventReason.RateLimited, EventDetail(bounce, "reason"));
        Assert.Contains("'rate-and-slot-probe'", bounce.EventMessage ?? "", StringComparison.Ordinal);
        Assert.Equal(0, (await ReadJobAsync(enqueued.JobId, ct)).FailureCount);
        Assert.NotNull(await ReadTurnAsync(meter, enqueued.JobId, ct));

        // The concurrency slot was taken before the meter was asked, so a denial must leave no lock row behind.
        Assert.Null(await ReadLockAsync(LockKindCode.Concurrency, meter, 0, ct));
        Assert.Null(await ReadLockAsync(LockKindCode.Concurrency, meter, 1, ct));

        // Bring the booked turn just past its instant, and the job with it: the meter's bookings are still minutes
        // ahead, so an admission here can only come from the turn, and the slot has to be taken again. Its start
        // state allows a start. The runner's grace is a fixed constant, so the row is stamped relative to that.
        await SetMeterAsync(meter, TimeSpan.FromMinutes(5), TimeSpan.FromHours(-1), ct);
        var jobId = enqueued.JobId;
        var ns = NamespaceId;

        // A due turn stays due until it starts, so however long the restart, the claim and the admission take, the
        // attempt starts on it.
        var turn = (await Database.GetUtcNowToTheMillisecondAsync(ct)).AddMilliseconds(-50);
        var justPast = turn.AddSeconds(RuntimeJobContext.RateReservationGraceSeconds);
        Assert.Equal(
            1,
            await Db.From<Acta.LockEntity>()
                .Where(l => l.NamespaceId == ns && l.Kind == LockKindCode.Turn && l.Key == meter && l.Slot == jobId)
                .UpdateOnlyAsync(() => new Acta.LockEntity { ExpiresAtUtc = justPast }, ct)
        );
        Assert.Equal(ControlAction.Applied, (await Jobs.RestartAsync(enqueued, ct: ct)).Action);

        Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(enqueued, ct));
        Assert.Single(RateLimitProbes.AdmittedAt(TestNamespace));
        Assert.Null(await ReadTurnAsync(meter, jobId, ct));
        Assert.Null(await ReadLockAsync(LockKindCode.Concurrency, meter, 0, ct));
    }

    private int NamespaceId => Runtime.RegisteredNamespaceIds[TestNamespace];

    private LocksOperations Locks => Services.GetRequiredService<LocksOperations>();

    /// <summary>The database's clock, which the meter judges every turn on.</summary>
    private IActaClock Database => Services.GetRequiredService<IActaClock>();

    private IDefinitions Definitions => Jobs.Definitions;

    // The name the runner meters on: a name folded to lowercase.
    private static string Meter(string key) => NameSyntax.Canonicalize(key, nameof(key), NameSyntax.ExtendedMaxLength);

    private Task<ReserveRateResponse> ReserveAsync(string meter, long jobId, CancellationToken ct) =>
        Locks.ReserveRateAsync(NamespaceId, meter, jobId, IntervalMilliseconds, Burst, GraceSeconds, ct);

    /// <summary>The meter's booking state, which every new job moves one interval and nothing else does.</summary>
    private async Task<DateTime?> BookingAsync(string meter, CancellationToken ct) => (await ReadMeterAsync(meter, ct))?.ExpiresAtUtc;

    /// <summary>
    /// Puts both of a new meter's instants <paramref name="ahead"/> of the database's now. The meter is created by a strict
    /// ten-minute reservation, whose start puts both instants ten minutes ahead, so no sweep can take the row before the
    /// update moves them.
    /// </summary>
    private async Task ParkMeterAsync(string meter, TimeSpan ahead, long ownerJobId, CancellationToken ct)
    {
        Assert.True(
            (await Locks.ReserveRateAsync(NamespaceId, meter, ownerJobId, StagingIntervalMilliseconds, 1, GraceSeconds, ct)).Admitted
        );
        await SetMeterAsync(meter, ahead, ahead, ct);
    }

    /// <summary>Puts the meter's booking state and start state at the given offsets from the database's now.</summary>
    private async Task SetMeterAsync(string meter, TimeSpan booking, TimeSpan nextStart, CancellationToken ct)
    {
        var now = await Database.GetUtcNowToTheMillisecondAsync(ct);
        var (bookingAt, nextStartAt) = (now.Add(booking), now.Add(nextStart));
        var ns = NamespaceId;
        Assert.Equal(
            1,
            await Db.From<Acta.LockEntity>()
                .Where(l => l.NamespaceId == ns && l.Kind == LockKindCode.Rate && l.Key == meter && l.Slot == 0)
                .UpdateOnlyAsync(() => new Acta.LockEntity { ExpiresAtUtc = bookingAt, NextStartAtUtc = nextStartAt }, ct)
        );
    }

    private Task<DateTime> StageTurnAsync(string meter, long jobId, TimeSpan age, CancellationToken ct) =>
        StageTurnAsync(meter, jobId, age, GraceSeconds, ct);

    /// <summary>
    /// Books <paramref name="jobId"/> a turn on a meter whose booking state is ahead, then stamps it
    /// <paramref name="age"/> from the database's now, and returns the turn. The row stores the turn plus
    /// <paramref name="graceSeconds"/>, which is what the sweep reads, so the stage goes through the stored form.
    /// </summary>
    private async Task<DateTime> StageTurnAsync(string meter, long jobId, TimeSpan age, int graceSeconds, CancellationToken ct)
    {
        Assert.False((await ReserveAsync(meter, jobId, ct)).Admitted);
        var turn = (await Database.GetUtcNowToTheMillisecondAsync(ct)).Add(age);
        var expires = turn.AddSeconds(graceSeconds);
        var ns = NamespaceId;
        var affected = await Db.From<Acta.LockEntity>()
            .Where(l => l.NamespaceId == ns && l.Kind == LockKindCode.Turn && l.Key == meter && l.Slot == jobId)
            .UpdateOnlyAsync(() => new Acta.LockEntity { ExpiresAtUtc = expires }, ct);
        Assert.Equal(1, affected);
        return turn;
    }

    private Task PurgeAsync(CancellationToken ct) =>
        RetentionTestOps.PurgeAsync(Services, NamespaceId, retentionDays: 3650, batchSize: 500, maxIterations: 20, ct);

    private Task<Acta.LockEntity?> ReadMeterAsync(string meter, CancellationToken ct) => ReadLockAsync(LockKindCode.Rate, meter, 0, ct);

    private Task<Acta.LockEntity?> ReadTurnAsync(string meter, long jobId, CancellationToken ct) =>
        ReadLockAsync(LockKindCode.Turn, meter, jobId, ct);

    private Task<Acta.LockEntity?> ReadLockAsync(LockKindCode kind, string key, long slot, CancellationToken ct)
    {
        var ns = NamespaceId;
        return Db.From<Acta.LockEntity>()
            .Where(l => l.NamespaceId == ns && l.Kind == kind && l.Key == key && l.Slot == slot)
            .SingleOrDefaultAsync(ct);
    }

    // Counted on job.rescheduled alone: one bounce also stamps the reason onto its
    // job.execution-yielded row, so an unfiltered count of the reason doubles every re-arm.
    private async Task<int> CountRateLimitedAsync(long jobId, CancellationToken ct) =>
        (
            await Db.From<EventEntity>()
                .Where(e => e.EntityCode == EntityCode.Job && e.EntityId == jobId && e.EventCode == EventCode.JobRescheduled)
                .ToListAsync(ct)
        ).Count(e => EventDetail(e, "reason") == EventReason.RateLimited);

    private static JobDescriptor Descriptor(string name, string rateLimit) =>
        new(
            JobName: name,
            HandlerType: typeof(RateLimitSpec),
            MethodName: "N/A",
            InputType: typeof(string),
            ResultType: null,
            InputPayloadFormat: JobPayloadFormat.Json,
            ResultPayloadFormat: null,
            Priority: JobPriorityCode.Normal,
            MaxAttempts: 3,
            EventRecording: EventRecordingCode.Audit,
            AlertProfile: AlertProfileCode.OnFailure,
            FiringFailurePolicy: FiringFailurePolicyCode.Continue,
            ScheduledDelivery: ScheduledDeliveryCode.Permanent,
            Invoker: static (_, _, _, _) => ValueTask.FromResult(new JobHandlerOutput(false, null)),
            DeserializeInput: static (_, _) => string.Empty,
            SerializeResult: null
        )
        {
            RateLimit = rateLimit,
            RateName = "rl-mismatch-key",
        };

    private async Task DriveUntilCompletedAsync(int jobs, int workers, CancellationToken ct)
    {
        var completed = 0;
        var deadline = DateTime.UtcNow + SpecWaits.Converge;
        await Task.WhenAll(
            Enumerable
                .Range(0, workers)
                .Select(async _ =>
                {
                    while (Volatile.Read(ref completed) < jobs && DateTime.UtcNow < deadline)
                    {
                        if (await Runtime.RunOnceAsync(TestNamespace, ct) == RunOnceStatus.Completed)
                        {
                            Interlocked.Increment(ref completed);
                        }
                        else
                        {
                            await Task.Delay(25, ct);
                        }
                    }
                })
        );

        Assert.Equal(jobs, completed);
    }
}
