using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Engine.Alerting;

/// <summary>
/// End-to-end conformance for the <c>sys.alerts</c> generate phase: drives a real failing job
/// (<c>retry-probe</c>, <c>OnFailure</c> profile, <c>MaxAttempts = 3</c>) to terminal Failed, runs the
/// projector, and asserts it classifies the finished <c>events</c> rows into the right automatic alerts
/// - first-failure for the non-terminal re-arms (collapsed onto one row), final-failure for the terminal
/// transition, which resolves the first-failure it supersedes - keying off the event triple, never the mutable
/// <c>job.failure_count</c>. A success only
/// resolves the job's open failure alerts and writes none of its own. A second pass emits nothing because
/// the cursor advanced. Runs on SqlServer and Postgres.
/// </summary>
[ConformanceSpec(
    "alerts-projection.classify",
    "The alerts projector classifies failures off events and resolves on success",
    Area = "Alerts",
    Contract = "The sys.alerts projector classifies finished events into first-failure and final-failure alerts, resolves them on success, and advances its cursor."
)]
[Deploys("flaky-recover", "no-alert-probe", "retry-probe")]
public sealed class AlertsProjectionSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<AlertsProjectionSpec>>
{
    private int NamespaceId => Runtime.RegisteredNamespaceIds[TestNamespace];

    [Fact(DisplayName = "First-failures collapse onto one row and the terminal transition emits FinalFailure")]
    public async Task Failure_lifecycle_projects_first_then_final_failure()
    {
        var ct = TestContext.Current.CancellationToken;
        RetryProbe.Reset(TestNamespace);

        var job = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "retry-probe", JobPayload.None), ct);

        // Three attempts: two in-budget re-arms (non-terminal failures), then terminal Failed.
        await AlertTestOps.RunUntilAttemptsAsync(Runtime, job, () => RetryProbe.Attempts(TestNamespace), 3, ct);

        await RunAlertsAsync(job.JobId, ct);

        var alerts = await ReadAlertsAsync(NamespaceId, ct);
        Assert.Equal(2, alerts.Count);
        Assert.All(alerts, a => Assert.Equal(job.JobId, a.JobId));

        var final = Assert.Single(alerts, a => a.Kind == AlertKindCode.FinalFailure);
        Assert.Equal(AlertSeverityCode.Error, final.SeverityCode);
        Assert.Equal(1, final.OccurrenceCount);
        Assert.Null(final.ResolvedAtUtc);

        var first = Assert.Single(alerts, a => a.Kind == AlertKindCode.FirstFailure);
        Assert.Equal(AlertSeverityCode.Warning, first.SeverityCode);
        Assert.Equal(2, first.OccurrenceCount); // two non-terminal failures collapsed onto one row

        // The final failure supersedes the first-failure incident in the same pass, before its send: it is resolved and
        // its notification never goes out, so a job that failed for good leaves one open alert.
        Assert.NotNull(first.ResolvedAtUtc);
        Assert.Equal(AlertDeliveryStatusCode.Suppressed, first.DeliveryStatusCode);
    }

    [Fact(DisplayName = "Cursor advance stops re-emission on a second pass")]
    public async Task Cursor_advances_so_a_second_pass_emits_nothing_new()
    {
        var ct = TestContext.Current.CancellationToken;
        RetryProbe.Reset(TestNamespace);

        var job = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "retry-probe", JobPayload.None), ct);
        await AlertTestOps.RunUntilAttemptsAsync(Runtime, job, () => RetryProbe.Attempts(TestNamespace), 3, ct);

        await RunAlertsAsync(job.JobId, ct);
        var afterFirst = (await ReadAlertsAsync(NamespaceId, ct)).Count;

        await RunAlertsAsync(job.JobId, ct);
        var afterSecond = (await ReadAlertsAsync(NamespaceId, ct)).Count;

        Assert.Equal(afterFirst, afterSecond);
    }

    [Fact(DisplayName = "Worker config provides the default channel")]
    public void Worker_config_provides_default_channel()
    {
        var registry = Services.GetRequiredService<AlertChannelRegistry>();
        var def = registry.Resolve(TestNamespace, "default");
        Assert.NotNull(def);
        Assert.True(def!.Enabled);
        Assert.Equal("log", def.TransportKind);
    }

    [Fact(DisplayName = "Default channel job alert is delivered")]
    public async Task Default_channel_job_alert_is_delivered()
    {
        var ct = TestContext.Current.CancellationToken;
        RetryProbe.Reset(TestNamespace);

        var job = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "retry-probe", JobPayload.None), ct);
        await AlertTestOps.RunUntilAttemptsAsync(Runtime, job, () => RetryProbe.Attempts(TestNamespace), 1, ct);

        // Generate + deliver: the OnFailure job has no explicit channel, so it routes to the seeded
        // "default" (log transport) and the deliver phase marks it Delivered.
        await RunAlertsAsync(job.JobId, ct);

        var alerts = await ReadAlertsAsync(NamespaceId, ct);
        Assert.NotEmpty(alerts);
        Assert.All(alerts, a => Assert.Equal("default", a.ChannelName));
        Assert.All(alerts, a => Assert.Equal(AlertDeliveryStatusCode.Delivered, a.DeliveryStatusCode));
    }

    [Fact(DisplayName = "Success resolves the open failure and writes no new alert")]
    public async Task Success_resolves_open_failure_and_writes_no_new_alert()
    {
        var ct = TestContext.Current.CancellationToken;
        FlakyRecoverProbe.Reset(TestNamespace);

        var job = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "flaky-recover", JobPayload.None), ct);

        // Attempt 1 fails -> re-arm. Project it: an open FirstFailure alert (unresolved).
        await AlertTestOps.RunUntilAttemptsAsync(Runtime, job, () => FlakyRecoverProbe.Attempts(TestNamespace), 1, ct);
        await RunAlertsAsync(job.JobId, ct);
        var afterFail = await ReadAlertsAsync(NamespaceId, ct);
        var firstFailure = Assert.Single(afterFail, a => a.Kind == AlertKindCode.FirstFailure);
        Assert.Null(firstFailure.ResolvedAtUtc);

        // Attempt 2 succeeds. Project it: the open failure resolves and nothing new is written.
        await AlertTestOps.RunUntilAttemptsAsync(Runtime, job, () => FlakyRecoverProbe.Attempts(TestNamespace), 2, ct);
        await RunAlertsAsync(job.JobId, ct);

        // "Nothing new" is proven positively, by pinning the whole alert set: Assert.Single over the
        // collection (not Assert.All, which passes vacuously on zero matches) shows the FirstFailure row
        // from before is still the ONLY row, then asserts it resolved. Asserting a kind is *absent*
        // would be unfalsifiable - it would pass even if projection stopped working entirely.
        var afterSuccess = await ReadAlertsAsync(NamespaceId, ct);
        var resolvedFirstFailure = Assert.Single(afterSuccess);
        Assert.Equal(AlertKindCode.FirstFailure, resolvedFirstFailure.Kind);
        Assert.Equal(job.JobId, resolvedFirstFailure.JobId);
        Assert.NotNull(resolvedFirstFailure.ResolvedAtUtc);

        // A further pass with no new events still writes nothing: the same single resolved row.
        await RunAlertsAsync(job.JobId, ct);
        var afterIdle = await ReadAlertsAsync(NamespaceId, ct);
        var stillOnlyRow = Assert.Single(afterIdle);
        Assert.Equal(AlertKindCode.FirstFailure, stillOnlyRow.Kind);
        Assert.NotNull(stillOnlyRow.ResolvedAtUtc);
    }

    [Fact(DisplayName = "A job's later attempts count on, resolve and reopen its incident whatever their event ids")]
    public async Task Later_attempts_move_the_incident_whatever_their_event_ids()
    {
        var ct = TestContext.Current.CancellationToken;
        FlakyRecoverProbe.Reset(TestNamespace, failingAttempts: 2);
        var job = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "flaky-recover", JobPayload.None), ct);
        await AlertTestOps.RunUntilAttemptsAsync(Runtime, job, () => FlakyRecoverProbe.Attempts(TestNamespace), 3, ct);
        Assert.Equal(ControlAction.Applied, (await Jobs.RestartAsync(job, ct: ct)).Action);
        FlakyRecoverProbe.Reset(TestNamespace);
        await AlertTestOps.RunUntilAttemptsAsync(Runtime, job, () => FlakyRecoverProbe.Attempts(TestNamespace), 1, ct);

        // Two failures, the success, and the failure after the restart, a second apart behind the horizon and each
        // under a lower id than the one before it.
        var written = (await Db.From<EventEntity>().Where(e => e.EntityCode == EntityCode.Job && e.EntityId == job.JobId).ToListAsync(ct))
            .Where(e => e.EventCode is EventCode.JobExecutionFailed or EventCode.JobExecutionSucceeded)
            .OrderBy(e => e.ExecutionNumber)
            .ToList();
        Assert.Equal([1L, 2L, 3L, 4L], written.Select(e => e.ExecutionNumber!.Value));
        var horizon = await AlertTestOps.HorizonOfThisMomentAsync(Services, ct);
        await StagedEvents.ReverseIdsAsync(Db, written, [.. written.Select((_, i) => horizon.AddSeconds(i - written.Count))], ct);

        await RunAlertsAsync(job.JobId, ct);

        var incidents = (await ReadAlertsAsync(NamespaceId, ct)).Where(a => a.Kind == AlertKindCode.FirstFailure).ToList();
        Assert.Equal(2, Assert.Single(incidents, a => a.ResolvedAtUtc is not null).OccurrenceCount);
        Assert.Equal(1, Assert.Single(incidents, a => a.ResolvedAtUtc is null).OccurrenceCount);
    }

    [Fact(
        DisplayName = "A failure and its job's success of one stamp: the success closes the failure's incident, whatever their event ids"
    )]
    public async Task A_success_of_the_same_stamp_closes_the_failure_whatever_their_event_ids()
    {
        var ct = TestContext.Current.CancellationToken;
        var (job, _) = await FailThenRecoverAtOneStampAsync(ct);

        await RunAlertsAsync(job.JobId, ct);

        var alert = Assert.Single(await ReadAlertsAsync(NamespaceId, ct));
        Assert.Equal(AlertKindCode.FirstFailure, alert.Kind);
        Assert.NotNull(alert.ResolvedAtUtc);
    }

    [Fact(
        DisplayName = "A batch that ends between a failure and its success of one stamp resumes on the success, which closes the incident"
    )]
    public async Task A_batch_ending_between_a_failure_and_its_success_resumes_on_the_success()
    {
        var ct = TestContext.Current.CancellationToken;
        var (job, successId) = await FailThenRecoverAtOneStampAsync(ct);

        await AlertTestOps.RunAlertsJobAsync(
            Services,
            TestNamespace,
            NamespaceId,
            job.JobId,
            options: null,
            drain: AlertsJob.DefaultDrain with
            {
                BatchSize = 1,
            },
            ct
        );

        Assert.NotNull(Assert.Single(await ReadAlertsAsync(NamespaceId, ct)).ResolvedAtUtc);
        Assert.Equal(successId, await AlertTestOps.ReadAlertsCursorAsync(Services, TestNamespace, NamespaceId, job.JobId, ct));
    }

    [Fact(DisplayName = "A None alert-profile job projects no alerts")]
    public async Task None_profile_job_projects_no_alerts()
    {
        var ct = TestContext.Current.CancellationToken;
        NoAlertProbe.Reset(TestNamespace);

        var job = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "no-alert-probe", JobPayload.None), ct);
        await AlertTestOps.RunUntilAttemptsAsync(Runtime, job, () => NoAlertProbe.Attempts(TestNamespace), 1, ct);

        await RunAlertsAsync(job.JobId, ct);

        Assert.Empty(await ReadAlertsAsync(NamespaceId, ct));
    }

    // Attempt 1 fails and attempt 2 succeeds, and both events then share one stamp behind the horizon with the success
    // under the lower id, as a server whose ids follow no commit order may leave them.
    private async Task<(EnqueueJobResponse Job, long SuccessId)> FailThenRecoverAtOneStampAsync(CancellationToken ct)
    {
        FlakyRecoverProbe.Reset(TestNamespace);
        var job = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "flaky-recover", JobPayload.None), ct);
        await AlertTestOps.RunUntilAttemptsAsync(Runtime, job, () => FlakyRecoverProbe.Attempts(TestNamespace), 2, ct);
        var written = (await Db.From<EventEntity>().Where(e => e.EntityCode == EntityCode.Job && e.EntityId == job.JobId).ToListAsync(ct))
            .Where(e => e.EventCode is EventCode.JobExecutionFailed or EventCode.JobExecutionSucceeded)
            .OrderBy(e => e.ExecutionNumber)
            .ToList();
        Assert.Equal([1L, 2L], written.Select(e => e.ExecutionNumber!.Value));
        var stamp = (await AlertTestOps.HorizonOfThisMomentAsync(Services, ct)).AddSeconds(-1);
        await StagedEvents.ReverseIdsAsync(Db, written, [stamp, stamp], ct);
        return (job, written.Min(e => e.Id));
    }

    // RunOnceAsync can no-op when a claim is lost to provider timing (notably MSSQL); loop until the probe
    // has actually executed `target` attempts so the projected event count is deterministic.
    private Task RunAlertsAsync(long cursorOwnerJobId, CancellationToken ct) =>
        AlertTestOps.RunAlertsJobAsync(Services, TestNamespace, NamespaceId, cursorOwnerJobId, options: null, drain: null, ct);
}
