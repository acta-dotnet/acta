using Xunit;

namespace Acta.Tests.Execution;

/// <summary>
/// Unit pins for concurrency admission in <see cref="WorkerExecutor.ExecuteAsync"/>, driven by
/// <see cref="WorkerExecutorHarness"/>'s scripted slot store: which key and how many slots the runner
/// asks for, that a lost race tries again at most limit times, that a granted slot is released once the
/// handler is done, and that a denied slot skips the handler and settles the attempt as a budget-neutral
/// re-arm with the bounce delay after one try.
/// </summary>
public sealed class WorkerExecutorConcurrencyAdmissionTests
{
    [Fact]
    public async Task No_key_and_no_limit_takes_no_slot_at_all()
    {
        var harness = new WorkerExecutorHarness();

        var outcome = await harness.RunAsync();

        Assert.Equal(RunOnceStatus.Completed, outcome);
        Assert.Empty(harness.SlotRequests);
    }

    [Fact]
    public async Task A_persisted_key_with_no_limit_asks_for_one_slot_on_that_key()
    {
        // The pre-limit mutex, unchanged in meaning: the enqueue's key, a single slot.
        var harness = new WorkerExecutorHarness(concurrencyKey: "customer-1");

        var outcome = await harness.RunAsync();

        var request = Assert.Single(harness.SlotRequests);
        Assert.Equal(RunOnceStatus.Completed, outcome);
        Assert.Equal((1, "customer-1"), (request.NamespaceId, request.Key));
        Assert.Equal(1, request.Limit);
        Assert.Equal(1, harness.SlotReleases);
    }

    [Fact]
    public async Task A_limit_with_no_key_gates_on_the_definition_name()
    {
        var harness = new WorkerExecutorHarness(concurrencyLimit: 4);

        await harness.RunAsync();

        var request = Assert.Single(harness.SlotRequests);
        Assert.Equal((1, "harness-job"), (request.NamespaceId, request.Key));
        Assert.Equal(4, request.Limit);
    }

    [Fact]
    public async Task A_persisted_key_and_a_limit_gate_on_the_key_with_the_definitions_slot_count()
    {
        var harness = new WorkerExecutorHarness(concurrencyKey: "customer-1", concurrencyLimit: 4);

        await harness.RunAsync();

        var request = Assert.Single(harness.SlotRequests);
        Assert.Equal((1, "customer-1"), (request.NamespaceId, request.Key));
        Assert.Equal(4, request.Limit);
    }

    [Fact]
    public async Task A_denied_slot_skips_the_handler_and_re_arms_budget_neutral()
    {
        var harness = new WorkerExecutorHarness(concurrencyKey: "customer-1", slotGranted: false);

        var outcome = await harness.RunAsync();

        var completion = harness.Completion;
        Assert.Equal(RunOnceStatus.Rearmed, outcome);
        Assert.False(harness.HandlerRan);
        Assert.Equal(CompletionKind.Rescheduled, completion.Outcome);
        Assert.Equal(EventReason.ConcurrencyKeyHeld, completion.Reason);
        Assert.Single(harness.SlotRequests);

        // Budget-neutral: the fixed bounce delay re-arms the row and no failure count is written at
        // all, so the next attempt reads the budget exactly as this one found it.
        Assert.Equal(new JobsOptions().ConcurrencyKeyBounceDelaySeconds, completion.RescheduleDelaySeconds);
        Assert.Null(completion.FailureCount);

        // Nothing was taken, so nothing is released; a release here would free another holder's slot.
        Assert.Equal(0, harness.SlotReleases);
    }

    [Fact]
    public async Task A_lost_slot_race_tries_again_and_runs_the_handler()
    {
        var harness = new WorkerExecutorHarness(concurrencyKey: "customer-1", concurrencyLimit: 4, slotRacesLost: 2);

        var outcome = await harness.RunAsync();

        Assert.Equal(RunOnceStatus.Completed, outcome);
        Assert.Equal(3, harness.SlotRequests.Count);
        Assert.Equal(1, harness.SlotReleases);
    }

    [Fact]
    public async Task Admission_that_loses_a_race_for_every_slot_bounces_after_limit_tries()
    {
        // Each lost race is a slot another admission took, so after limit of them every slot was taken.
        var harness = new WorkerExecutorHarness(concurrencyKey: "customer-1", concurrencyLimit: 3, slotRacesLost: int.MaxValue);

        var outcome = await harness.RunAsync();

        Assert.Equal(RunOnceStatus.Rearmed, outcome);
        Assert.False(harness.HandlerRan);
        Assert.Equal(EventReason.ConcurrencyKeyHeld, harness.Completion.Reason);
        Assert.Equal(3, harness.SlotRequests.Count);
    }

    [Fact]
    public async Task A_system_definition_name_is_a_valid_default_key()
    {
        // The default key is the definition name, and a system job may carry a limit; the public
        // system-prefix rule belongs to enqueue keys, which were validated there already. A rejection
        // here would bounce every attempt of sys.retention without ever running it.
        var harness = new WorkerExecutorHarness(concurrencyLimit: 2, jobName: "sys.retention");

        var outcome = await harness.RunAsync();

        Assert.Equal(RunOnceStatus.Completed, outcome);
        Assert.Equal("sys.retention", Assert.Single(harness.SlotRequests).Key);
    }

    [Fact]
    public async Task A_provider_error_on_slot_admission_bounces_instead_of_escaping()
    {
        var harness = new WorkerExecutorHarness(concurrencyKey: "customer-1", slotThrows: true);

        var outcome = await harness.RunAsync();

        // The row is Executing under this worker and the heartbeat renews it from database state, so
        // an exception that escaped here would strand it until the process restarts. The attempt
        // bounces like a held slot: budget-neutral, the fixed delay, no handler run.
        var completion = harness.Completion;
        Assert.Equal(RunOnceStatus.Rearmed, outcome);
        Assert.False(harness.HandlerRan);
        Assert.Equal(CompletionKind.Rescheduled, completion.Outcome);
        Assert.Null(completion.Reason);
        Assert.Equal("Admission failed on a provider error; the attempt re-armed instead of running.", completion.EventMessage);
        Assert.Equal(new JobsOptions().ConcurrencyKeyBounceDelaySeconds, completion.RescheduleDelaySeconds);
        Assert.Null(completion.FailureCount);
        Assert.Equal(0, harness.SlotReleases);
    }
}
