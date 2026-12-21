// How to test that a crash after a reset doesn't charge a customer twice
// A permanent job charges a plan in a step and resets its state as the firing's last line. A worker that dies
// after the reset and before the firing is recorded as done leaves no record of the charge, so the next attempt
// charges again, and only the step's idempotency key stops a second charge. The test loses an attempt at that
// exact point and counts what the payment provider received. Run it with
// `dotnet test learn/800-testing/807-testing-a-crash-after-a-reset`.
using System.Collections.Concurrent;
using Acta.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acta.Learn.CrashAfterReset;

public sealed class CrashAfterResetTests : IAsyncLifetime
{
    private const string Namespace = "crash-after-reset";
    private static readonly ScheduleLookup Monthly = new(Namespace, "charge-plan", "monthly");

    private readonly FakePayments _payments = new();
    private readonly HeldPause _pause = new();
    private IActaTestHost _host = null!;
    private JobRef _plan;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        var configuration = new ConfigurationBuilder().AddEnvironmentVariables().Build();

        _host = await ActaTestHost.StartAsync(
            (j, schema) =>
            {
                j.UseLocalDatabase(configuration, schema);
                j.AddWorker<CrashAfterResetJobs>();
            },
            new ActaTestHostOptions
            {
                ConfigureServices = services =>
                {
                    services.AddSingleton<IPayments>(_payments);
                    services.AddSingleton<Pause>(_pause);
                },
            },
            Ct
        );
        _plan = (await _host.Jobs.Schedules.GetAsync(Monthly, Ct))!.JobRef!.Value;
    }

    public async ValueTask DisposeAsync()
    {
        // A start that failed left no host, and its own error is the one to read.
        if (_host is not null)
        {
            await _host.DisposeAsync();
        }
    }

    [Fact]
    public async Task A_firing_whose_attempt_is_lost_after_the_reset_charges_the_customer_once()
    {
        // learn: 3. Hold the attempt after its reset
        // The run is started and not awaited. The attempt charges, resets, and then waits at the pause the test
        // registered, still holding its lease: the charge is made, its record is gone, the firing is not done.
        _pause.HoldNext = true;
        await TriggerAsync();
        var lost = _host.RunOnceAsync(_plan, Ct);
        await _pause.Reached.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        var key = Assert.Single(_payments.Requests);
        // learn: end

        // learn: 4. Lose the attempt, and let recovery reclaim it
        // To the database a dead worker is a lease nobody renews. The test ends the lease, and one recovery pass
        // makes the job Ready again for a new attempt of the same firing.
        await _host.ExpireExecutionLeaseAsync(_plan, Ct);
        Assert.Equal(1, (await _host.RunRecoveryOnceAsync(Namespace, Ct)).ReclaimedJobs);
        // learn: end

        // learn: 5. Let the lost attempt go, and run the firing again
        // What the lost attempt reports is refused, since recovery took the job from it. The drive that carried it
        // then claims the reclaimed job itself and answers `Succeeded`, or claims nothing, and a second drive runs
        // the new attempt. Either way the handler runs again from the top.
        _pause.Release.TrySetResult();
        var outcome = await lost;
        if (outcome == ActaRunStatus.NothingClaimed)
        {
            outcome = await _host.RunOnceAsync(_plan, Ct);
        }
        Assert.Equal(ActaRunStatus.Succeeded, outcome);
        // learn: end

        // learn: 6. The same firing: two requests, one key, one charge
        // The second attempt found no record of the step and called the provider again. It sent the key the first
        // attempt sent, so the provider answered with the charge it had already made.
        Assert.Equal(new[] { key, key }, _payments.Requests);
        Assert.Single(_payments.Charges);
        // learn: end
    }

    [Fact]
    public async Task The_next_firing_charges_the_customer_again_under_a_key_of_its_own()
    {
        await TriggerAsync();
        Assert.Equal(ActaRunStatus.Succeeded, await _host.RunOnceAsync(_plan, Ct));
        var first = Assert.Single(_payments.Requests);

        // learn: 7. The next firing: another key, a second charge
        // Next month's firing has another firing id, so its step has another name and another key. The provider
        // has never seen that key and charges: the key that stops a repeat does not stop the next month.
        await TriggerAsync();
        Assert.Equal(ActaRunStatus.Succeeded, await _host.RunOnceAsync(_plan, Ct));

        Assert.Equal(2, _payments.Requests.Count);
        Assert.NotEqual(first, _payments.Requests.Last());
        Assert.Equal(2, _payments.Charges.Count);
        // learn: end
    }

    /// <summary>Triggers the schedule by hand, in place of waiting for the first of the month.</summary>
    private async Task TriggerAsync() =>
        Assert.Equal(ControlAction.Applied, (await _host.Jobs.Schedules.TriggerAsync(Monthly, ct: Ct)).Action);

    /// <summary>
    /// A payment provider a test can read. Like Stripe, it keeps a charge under the request's idempotency key and
    /// answers a request that repeats a key with the charge it made the first time.
    /// </summary>
    private sealed class FakePayments : IPayments
    {
        private readonly ConcurrentQueue<string> _requests = new();
        private readonly ConcurrentDictionary<string, string> _charges = new();

        /// <summary>The idempotency key of every request received, in order.</summary>
        public IReadOnlyCollection<string> Requests => _requests;

        /// <summary>The charges made, each under the key of the request that made it.</summary>
        public IReadOnlyDictionary<string, string> Charges => _charges;

        public Task<string> ChargeAsync(string customer, int amountCents, string idempotencyKey, CancellationToken ct)
        {
            _requests.Enqueue(idempotencyKey);
            return Task.FromResult(_charges.GetOrAdd(idempotencyKey, _ => $"ch_{_charges.Count + 1}"));
        }
    }

    /// <summary>The pause as a test holds it: the next attempt to reach it waits there until the test releases it.</summary>
    private sealed class HeldPause : Pause
    {
        public bool HoldNext { get; set; }

        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task AfterResetAsync(CancellationToken ct)
        {
            if (!HoldNext)
            {
                return;
            }

            HoldNext = false;
            Reached.TrySetResult();
            await Release.Task.WaitAsync(ct);
        }
    }
}
