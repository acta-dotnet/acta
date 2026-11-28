using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Engine.Alerting;

/// <summary>
/// Conformance for alert profile gating: <c>OnFinalFailure</c> and <c>Info</c> profiles suppress
/// non-terminal failures and only emit on terminal transitions; <c>SysCritical</c> always emits
/// at Critical severity for every failure transition; and a resolved FinalFailure alert stays resolved
/// when the same deduplication key fires again - that firing opens a second incident row of its own.
/// </summary>
[ConformanceSpec(
    "alert.profile-matrix",
    "Alert profiles gate emission and severity per profile",
    Area = "Alerts",
    Contract = "Each alert profile gates non-terminal emission and severity, and a re-fire on a resolved alert's key opens a fresh incident rather than re-opening it."
)]
[Deploys("info-alert-probe", "on-final-failure-probe", "sys-critical-probe")]
public sealed class AlertProfileMatrixSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<AlertProfileMatrixSpec>>
{
    private int NamespaceId => Runtime.RegisteredNamespaceIds[TestNamespace];

    [Fact(DisplayName = "OnFinalFailure emits no alert on non-terminal failure then one FinalFailure Error on terminal")]
    public async Task OnFinalFailure_skips_non_terminal_then_emits_final_failure_on_terminal()
    {
        var ct = TestContext.Current.CancellationToken;
        OnFinalFailureProbe.Reset(TestNamespace);

        var job = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "on-final-failure-probe", JobPayload.None), ct);

        // Attempt 1: non-terminal failure. OnFinalFailure suppresses it: zero alerts.
        await AlertTestOps.RunUntilAttemptsAsync(Runtime, job, () => OnFinalFailureProbe.Attempts(TestNamespace), 1, ct);
        await RunAlertsAsync(job.JobId, ct);
        Assert.Empty(await ReadAlertsAsync(NamespaceId, ct));

        // Attempt 2: terminal Failed. OnFinalFailure emits exactly one FinalFailure at Error.
        await AlertTestOps.RunUntilAttemptsAsync(Runtime, job, () => OnFinalFailureProbe.Attempts(TestNamespace), 2, ct);
        await RunAlertsAsync(job.JobId, ct);

        var alerts = await ReadAlertsAsync(NamespaceId, ct);
        var final = Assert.Single(alerts);
        Assert.Equal(AlertKindCode.FinalFailure, final.Kind);
        Assert.Equal(AlertSeverityCode.Error, final.SeverityCode);
        Assert.Equal(1, final.OccurrenceCount);
        Assert.Null(final.ResolvedAtUtc);
    }

    [Fact(DisplayName = "Info emits no alert on non-terminal failure then one FinalFailure at Info severity on terminal")]
    public async Task Info_skips_non_terminal_then_emits_final_failure_at_info_severity()
    {
        var ct = TestContext.Current.CancellationToken;
        InfoAlertProbe.Reset(TestNamespace);

        var job = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "info-alert-probe", JobPayload.None), ct);

        // Attempt 1: non-terminal failure. Info suppresses it: zero alerts.
        await AlertTestOps.RunUntilAttemptsAsync(Runtime, job, () => InfoAlertProbe.Attempts(TestNamespace), 1, ct);
        await RunAlertsAsync(job.JobId, ct);
        Assert.Empty(await ReadAlertsAsync(NamespaceId, ct));

        // Attempt 2: terminal Failed. Info emits exactly one FinalFailure at Info severity (not Error).
        await AlertTestOps.RunUntilAttemptsAsync(Runtime, job, () => InfoAlertProbe.Attempts(TestNamespace), 2, ct);
        await RunAlertsAsync(job.JobId, ct);

        var alerts = await ReadAlertsAsync(NamespaceId, ct);
        var final = Assert.Single(alerts);
        Assert.Equal(AlertKindCode.FinalFailure, final.Kind);
        Assert.Equal(AlertSeverityCode.Info, final.SeverityCode);
        Assert.Equal(1, final.OccurrenceCount);
        Assert.Null(final.ResolvedAtUtc);
    }

    [Fact(DisplayName = "SysCritical emits Critical FirstFailure on non-terminal and Critical FinalFailure on terminal")]
    public async Task SysCritical_emits_critical_first_failure_and_critical_final_failure()
    {
        var ct = TestContext.Current.CancellationToken;
        SysCriticalProbe.Reset(TestNamespace);

        var job = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "sys-critical-probe", JobPayload.None), ct);

        // Attempt 1: non-terminal failure. SysCritical emits a FirstFailure at Critical.
        await AlertTestOps.RunUntilAttemptsAsync(Runtime, job, () => SysCriticalProbe.Attempts(TestNamespace), 1, ct);
        await RunAlertsAsync(job.JobId, ct);

        var afterFirst = await ReadAlertsAsync(NamespaceId, ct);
        var firstFailure = Assert.Single(afterFirst);
        Assert.Equal(AlertKindCode.FirstFailure, firstFailure.Kind);
        Assert.Equal(AlertSeverityCode.Critical, firstFailure.SeverityCode);
        Assert.Equal(1, firstFailure.OccurrenceCount);

        // Attempt 2: terminal Failed. SysCritical adds a FinalFailure at Critical; FirstFailure stays.
        await AlertTestOps.RunUntilAttemptsAsync(Runtime, job, () => SysCriticalProbe.Attempts(TestNamespace), 2, ct);
        await RunAlertsAsync(job.JobId, ct);

        var afterTerminal = await ReadAlertsAsync(NamespaceId, ct);
        Assert.Equal(2, afterTerminal.Count);
        var finalFailure = Assert.Single(afterTerminal, a => a.Kind == AlertKindCode.FinalFailure);
        Assert.Equal(AlertSeverityCode.Critical, finalFailure.SeverityCode);
        Assert.Equal(1, finalFailure.OccurrenceCount);
        Assert.Null(finalFailure.ResolvedAtUtc);
        Assert.All(afterTerminal, a => Assert.Equal(AlertSeverityCode.Critical, a.SeverityCode));
    }

    [Fact(DisplayName = "A resolved OnFinalFailure FinalFailure stays resolved and the same key's next firing opens a second incident")]
    public async Task Resolved_alert_is_not_reopened_by_a_later_raise_on_its_key()
    {
        var ct = TestContext.Current.CancellationToken;
        OnFinalFailureProbe.Reset(TestNamespace);

        // Drive to terminal (2 attempts) to produce a FinalFailure alert.
        var job = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "on-final-failure-probe", JobPayload.None), ct);
        await AlertTestOps.RunUntilAttemptsAsync(Runtime, job, () => OnFinalFailureProbe.Attempts(TestNamespace), 2, ct);
        await RunAlertsAsync(job.JobId, ct);

        // Capture the emitted alert's incident identity.
        var alerts = await ReadAlertsAsync(NamespaceId, ct);
        var seeded = Assert.Single(alerts, a => a.Kind == AlertKindCode.FinalFailure);
        Assert.Equal(1, seeded.OccurrenceCount);
        Assert.Null(seeded.ResolvedAtUtc);
        Assert.NotNull(seeded.DeduplicationKey);

        // Resolve it, standing in for the success that would close it: an attempt past every failure
        // the projector already stamped on the row.
        await Services
            .GetRequiredService<AlertsOperations>()
            .ResolveAlertsAsync(NamespaceId, job.JobId, await NextExecutionNumberAsync(job.JobId, ct), ct);
        var afterResolve = await ReadAlertsAsync(NamespaceId, ct);
        var resolved = Assert.Single(afterResolve, a => a.Kind == AlertKindCode.FinalFailure);
        Assert.NotNull(resolved.ResolvedAtUtc);

        // Re-raise on the identical deduplication key. Resolution is terminal, so this cannot land on the
        // closed row: it opens a second incident beside it.
        await AlertTestOps.RaiseAsync(
            Services,
            TestNamespace,
            job.JobId,
            AlertSeverityCode.Error,
            AlertKindCode.FinalFailure,
            seeded.Title,
            seeded.AlertMessage,
            seeded.ChannelName,
            AlertDeliveryStatusCode.Pending,
            seeded.DeduplicationKey,
            ct
        );

        // Two rows on the one key: the first still closed at the instant it closed, the second open and
        // counting from 1. The resolved timestamp is asserted equal, not merely non-null, because a raise
        // that re-stamped it would look identical to one that left it alone.
        var afterRefire = await ReadAlertsAsync(NamespaceId, ct);
        var incidents = afterRefire.Where(a => a.Kind == AlertKindCode.FinalFailure).ToList();
        Assert.Equal(2, incidents.Count);
        var closed = Assert.Single(incidents, a => a.Id == seeded.Id);
        Assert.Equal(resolved.ResolvedAtUtc, closed.ResolvedAtUtc);
        Assert.Equal(1, closed.OccurrenceCount);
        var fresh = Assert.Single(incidents, a => a.Id != seeded.Id);
        Assert.Null(fresh.ResolvedAtUtc);
        Assert.Equal(1, fresh.OccurrenceCount);
        Assert.NotEqual(seeded.AlertRef, fresh.AlertRef);
    }

    private Task RunAlertsAsync(long cursorOwnerJobId, CancellationToken ct) =>
        AlertTestOps.RunAlertsJobAsync(Services, TestNamespace, NamespaceId, cursorOwnerJobId, options: null, drain: null, ct);
}
