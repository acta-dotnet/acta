using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Engine.Worker;

/// <summary>
/// A worker can claim work it cannot run. Claims are selected by namespace and the descriptor index is
/// a process-side dictionary, so a definition dropped from a manifest whose jobs still exist - and
/// every rolling deploy, where one version of the manifest is live beside another - hands some worker
/// a job with no handler behind it. The contract is that the claim is handed back: Ready, lease
/// cleared, retry budget untouched, due again after a short delay. Refusing it by throwing would
/// leave the row leased instead, because the claim has already stamped the lease, until it lapsed
/// for crash recovery to reclaim.
/// <para>The bounce also teaches the worker: the definition is excluded from its later claims, so the
/// cost of an incapable deployment is one bounce per definition rather than one per job per
/// safety-poll interval. The exclusion is per process and reaches the scanning claim only - a caller
/// naming a job id still gets the bounce.</para>
/// </summary>
[ConformanceSpec(
    "execution.unsupported-definition-claim",
    "A claim with no handler is handed back, and its definition is not claimed again",
    Area = "Execution",
    Contract = "A claimed job this worker has no descriptor for returns to Ready budget-neutral, and the worker stops claiming that definition."
)]
[Deploys("add-numbers", "failures-audit-probe")]
public sealed class UnsupportedDefinitionClaimSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<UnsupportedDefinitionClaimSpec>>
{
    private const string AuditedJob = "add-numbers";

    // Declared at EventRecording = Failures, which is the level a bounce must write nothing at: nothing failed.
    private const string FailuresAuditedJob = "failures-audit-probe";

    private int NamespaceId => Runtime.RegisteredNamespaceIds[TestNamespace];

    [Fact(
        DisplayName = "A claimed job with no handler in this deployment returns to Ready with the lease cleared, failure_count untouched, and next_run_at_utc pushed by the re-arm delay"
    )]
    public async Task An_unsupported_claim_is_returned_to_ready_budget_neutral()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await EnqueueAndForgetDescriptorAsync(AuditedJob, ct);

        Assert.Equal(RunOnceStatus.Rearmed, await Runtime.RunOnceAsync(enqueued, ct));

        var job = await ReadJobAsync(enqueued.JobId, ct);
        Assert.Equal(JobStatusCode.Ready, job.Status);
        Assert.Null(job.LeasedByWorkerId);
        Assert.Null(job.LeaseExpiresAtUtc);

        // Budget-neutral: the bounce charges no failure and consumes no attempt beyond the one the
        // claim itself took, so a definition that stays missing cannot burn a job's retries.
        Assert.Equal(0, job.FailureCount);
        Assert.Equal(1, job.ExecutionNumber);

        // Held back by exactly the re-arm delay rather than immediately re-claimable or parked far out, measured
        // against the routine's own clock stamp (one instant per completion) so no host-clock comparison is involved.
        Assert.NotNull(job.NextRunAtUtc);
        var rearmed = job.ModifiedAtUtc.AddSeconds(RearmDelaySeconds);
        Assert.True(
            job.NextRunAtUtc >= rearmed && job.NextRunAtUtc <= rearmed.AddSeconds(1),
            $"the re-arm pushed next_run_at_utc by the safety-poll interval: next run {job.NextRunAtUtc:O}, modified "
                + $"{job.ModifiedAtUtc:O}, delay {RearmDelaySeconds}s, version {job.Version}"
        );

        // Nothing is left in flight: the claim's entry leaves the registry with the hand-back, and the
        // claim never became an attempt.
        Assert.Equal(0, Runtime.InFlightCount);
    }

    [Fact(DisplayName = "The worker heartbeat renews no lease for a job it handed back")]
    public async Task The_heartbeat_renews_nothing_for_a_handed_back_job()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await EnqueueAndForgetDescriptorAsync(AuditedJob, ct);

        Assert.Equal(RunOnceStatus.Rearmed, await Runtime.RunOnceAsync(enqueued, ct));
        await RunAnsweredHeartbeatAsync(ct);

        var job = await ReadJobAsync(enqueued.JobId, ct);
        Assert.Equal(JobStatusCode.Ready, job.Status);
        Assert.Null(job.LeaseExpiresAtUtc);
    }

    [Fact(DisplayName = "Under Audit the bounce writes one yielded attempt on the definition; under Failures it writes none")]
    public async Task The_bounce_is_recorded_under_audit_and_silent_under_failures()
    {
        var ct = TestContext.Current.CancellationToken;
        var audited = await EnqueueAndForgetDescriptorAsync(AuditedJob, ct);
        var quiet = await EnqueueAndForgetDescriptorAsync(FailuresAuditedJob, ct);

        Assert.Equal(RunOnceStatus.Rearmed, await Runtime.RunOnceAsync(audited, ct));
        Assert.Equal(RunOnceStatus.Rearmed, await Runtime.RunOnceAsync(quiet, ct));

        var yielded = await ReadSingleEventAsync(audited.JobId, EventCode.JobExecutionYielded, ct);
        Assert.Equal("rescheduled", EventDetail(yielded, "outcome"));

        // No reason describes a worker declining a claim, so none is written; the job's event tells the
        // operator-readable story with no id in it, and the event row names the definition whose handler is missing.
        Assert.Null(EventDetail(yielded, "reason"));
        Assert.Null(yielded.EventMessage);
        Assert.Equal(
            "No handler for the job's definition in this deployment; returned to Ready for a worker that has one.",
            (await ReadSingleEventAsync(audited.JobId, EventCode.JobRescheduled, ct)).EventMessage
        );
        Assert.Equal((await ReadJobAsync(audited.JobId, ct)).DefinitionId, yielded.DefinitionId);

        // Failures records every failed attempt, and a bounce is not one.
        Assert.Empty(await GetEventsByJobId.Run(Services, quiet.JobId, ct));
    }

    [Fact(DisplayName = "A handed-back job runs to completion on the next tick once a descriptor for it is back")]
    public async Task A_handed_back_job_runs_once_a_descriptor_is_back()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await EnqueueAndForgetDescriptorAsync(AuditedJob, ct);
        var definitionId = DefinitionId(AuditedJob);
        var descriptor = Forgotten(definitionId);

        Assert.Equal(RunOnceStatus.Rearmed, await Runtime.RunOnceAsync(enqueued, ct));

        // What the bounce is for: the row is claimable again, and a process that carries the handler
        // runs it with no operator intervention and no retry spent. The row is staged due so the drive
        // does not wait out the re-arm delay the first fact pins, and a by-id claim never consults the
        // exclusion the bounce recorded.
        Runtime.Descriptors[definitionId] = descriptor;
        Assert.Equal(JobStatusCode.Ready, (await ReadJobAsync(enqueued.JobId, ct)).Status);
        await ChaosSpecHelpers.SetReadyAsync(Db, enqueued.JobId, ct);
        Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(enqueued, ct));

        var job = await ReadJobAsync(enqueued.JobId, ct);
        Assert.Equal(JobStatusCode.Succeeded, job.Status);
        Assert.Equal(0, job.FailureCount);
    }

    [Fact(
        DisplayName = "After one bounce the worker's namespace claims skip that definition and still take the rest of the namespace's work"
    )]
    public async Task A_bounced_definition_is_not_claimed_again_by_this_worker()
    {
        var ct = TestContext.Current.CancellationToken;
        var firstUnsupported = await EnqueueAndForgetDescriptorAsync(AuditedJob, ct);
        var secondUnsupported = await Jobs.EnqueueAsync(
            new EnqueueJobRequest(TestNamespace, AuditedJob, JobPayload.Json(new AddNumbers(2, 3))),
            ct
        );
        var supported = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, FailuresAuditedJob, JobPayload.None), ct);

        // Namespace-level ticks, because the exclusion lives on the scanning claim: the by-id path
        // still hands a named row back.
        var outcomes = await TickUntilAsync(
            async () =>
                Runtime.UnsupportedDefinitionIdsSnapshot.Contains(DefinitionId(AuditedJob))
                && (await ReadJobAsync(supported.JobId, ct)).Status == JobStatusCode.Succeeded,
            ct
        );
        Assert.Contains(RunOnceStatus.Rearmed, outcomes);
        Assert.Contains(RunOnceStatus.Completed, outcomes);

        // One bounce for the definition, not one per job: the second row is not claimed, which the
        // empty tick and its untouched execution_number are the evidence for. Both are Ready and due,
        // so nothing but the exclusion is holding them back.
        Assert.Equal(RunOnceStatus.NothingClaimed, await Runtime.RunOnceAsync(TestNamespace, ct));
        var first = await ReadJobAsync(firstUnsupported.JobId, ct);
        var second = await ReadJobAsync(secondUnsupported.JobId, ct);
        Assert.Equal(JobStatusCode.Ready, first.Status);
        Assert.Equal(JobStatusCode.Ready, second.Status);
        Assert.Equal(0, first.FailureCount);
        Assert.Equal(0, second.FailureCount);
        Assert.Equal(1, first.ExecutionNumber + second.ExecutionNumber);
    }

    [Fact(
        DisplayName = "Every unsupported definition in a namespace is bounced once and then excluded, whatever order the claims arrive in"
    )]
    public async Task Several_unsupported_definitions_in_one_batch_are_all_released_and_learned()
    {
        var ct = TestContext.Current.CancellationToken;
        var jobs = new List<long>();
        foreach (var jobName in new[] { AuditedJob, FailuresAuditedJob })
        {
            jobs.Add((await EnqueueAndForgetDescriptorAsync(jobName, ct)).JobId);
            var payload = jobName == AuditedJob ? JobPayload.Json(new AddNumbers(2, 3)) : JobPayload.None;
            jobs.Add((await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, jobName, payload), ct)).JobId);
            jobs.Add((await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, jobName, payload), ct)).JobId);
        }

        int[] definitions = [DefinitionId(AuditedJob), DefinitionId(FailuresAuditedJob)];
        await TickUntilAsync(() => Task.FromResult(definitions.All(id => Runtime.UnsupportedDefinitionIdsSnapshot.Contains(id))), ct);
        Assert.Equal(RunOnceStatus.NothingClaimed, await Runtime.RunOnceAsync(TestNamespace, ct));

        var rows = new List<TestJobRow>();
        foreach (var jobId in jobs)
        {
            rows.Add(await ReadJobAsync(jobId, ct));
        }
        Assert.All(rows, row =>
        {
            Assert.Equal(JobStatusCode.Ready, row.Status);
            Assert.Equal(0, row.FailureCount);
            Assert.Null(row.LeasedByWorkerId);
        });

        // Two definitions, two bounces, each claimed exactly once: the claim that taught the worker
        // about the second definition is the only one the first definition's exclusion let through,
        // and no row was claimed again after its bounce.
        Assert.Equal(2, rows.Count(row => row.ExecutionNumber == 1));
        Assert.DoesNotContain(rows, row => row.ExecutionNumber > 1);
    }

    /// <summary>
    /// Whole seconds of re-arm delay the executor applies, read from the same option it reads so the
    /// pin follows a configured interval instead of a copied constant.
    /// </summary>
    private int RearmDelaySeconds =>
        (int)Math.Ceiling(Services.GetRequiredService<IOptions<JobsOptions>>().Value.Advanced.SafetyPollInterval.TotalSeconds);

    // The id comes from the runtime's descriptor index, which a fact empties to forget a job, so each is kept from its
    // first lookup, made before the fact removes it.
    private readonly Dictionary<string, int> _definitionIds = new(StringComparer.Ordinal);

    private int DefinitionId(string jobName)
    {
        if (!_definitionIds.TryGetValue(jobName, out var id))
        {
            id = Runtime.TryGetDefinitionId(jobName, out var found)
                ? found
                : throw new InvalidOperationException($"'{jobName}' is not registered in the test namespace.");
            _definitionIds[jobName] = id;
        }

        return id;
    }

    private JobDescriptor Forgotten(int definitionId) =>
        _forgotten.TryGetValue(definitionId, out var descriptor)
            ? descriptor
            : throw new InvalidOperationException($"definition {definitionId} was never dropped from the index.");

    private readonly Dictionary<int, JobDescriptor> _forgotten = [];

    /// <summary>
    /// Enqueues one job through the public API, then drops its descriptor from the live worker index
    /// the way a deployment that removed the handler would. The catalog row stays: a definition is
    /// retired by registration, not by one worker's manifest, and the jobs outlive both.
    /// </summary>
    private async Task<EnqueueJobResponse> EnqueueAndForgetDescriptorAsync(string jobName, CancellationToken ct)
    {
        var payload = jobName == AuditedJob ? JobPayload.Json(new AddNumbers(2, 3)) : JobPayload.None;
        var enqueued = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, jobName, payload), ct);

        var definitionId = DefinitionId(jobName);
        Assert.True(Runtime.Descriptors.TryRemove(definitionId, out var removed));
        _forgotten[definitionId] = removed!;
        return enqueued;
    }
}
