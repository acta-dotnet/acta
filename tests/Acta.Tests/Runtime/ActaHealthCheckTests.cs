using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Xunit;

namespace Acta.Tests.Runtime;

/// <summary>
/// The host's health check: Healthy while work moves, Degraded when it does not, and failed only when the ledger does
/// not answer or one of this host's workers stopped heartbeating. A host with no worker is never failed for having
/// none, and a hub reads nothing.
/// </summary>
public sealed class ActaHealthCheckTests
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(45);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void An_idle_ledger_is_healthy_and_carries_the_overview_as_data()
    {
        var result = Judge((null, Overview(failed: 3, alerts: 2, criticalAlerts: 1), null));

        // Failed jobs and open alerts, critical ones included, are reported and move no level.
        Assert.Equal(HealthStatus.Healthy, result.Status);
        Assert.Equal(3L, result.Data["failedCount"]);
        Assert.Equal(2L, result.Data["unresolvedAlertCount"]);
        Assert.Equal(1L, result.Data["unresolvedCriticalAlertCount"]);
        Assert.Equal(0L, result.Data["readyCount"]);
        Assert.False(result.Data.ContainsKey("oldestReadyAgeSeconds"));
        Assert.False(result.Data.ContainsKey("scheduleLagSeconds"));
    }

    [Fact]
    public void Due_jobs_with_no_live_worker_are_degraded()
    {
        var result = Judge((null, Overview(ready: 4, oldestReadyAge: 0, capacity: 0), null));

        Assert.Equal(HealthStatus.Degraded, result.Status);
        Assert.Equal("Work is not moving: due jobs with no live worker", result.Description);
    }

    [Fact]
    public void Jobs_that_wait_for_a_later_time_with_no_live_worker_are_healthy()
    {
        // Ready counts a job whose time has not come; only a due one has an age.
        var result = Judge((null, Overview(ready: 4, oldestReadyAge: null, capacity: 0), null));

        Assert.Equal(HealthStatus.Healthy, result.Status);
    }

    [Theory]
    [InlineData(60, 0, HealthStatus.Healthy)]
    [InlineData(61, 0, HealthStatus.Degraded)]
    [InlineData(300, 2, HealthStatus.Healthy)]
    [InlineData(301, 2, HealthStatus.Degraded)]
    public void The_oldest_due_job_may_wait_a_minute_with_nothing_executing_and_five_while_others_run(
        long oldestReadyAge,
        long executing,
        HealthStatus expected
    )
    {
        var result = Judge((null, Overview(ready: 1, oldestReadyAge: oldestReadyAge, executing: executing, capacity: 8), null));

        Assert.Equal(expected, result.Status);
    }

    [Theory]
    [InlineData(300, HealthStatus.Healthy)]
    [InlineData(301, HealthStatus.Degraded)]
    public void A_schedule_may_be_five_minutes_overdue(long scheduleLag, HealthStatus expected)
    {
        var result = Judge((null, Overview(capacity: 8, scheduleLag: scheduleLag), null));

        Assert.Equal(expected, result.Status);
    }

    [Fact]
    public void A_worker_of_this_host_silent_for_over_two_intervals_fails_the_check()
    {
        var beating = Judge(("orders", Overview(capacity: 8), 2 * Interval));
        var silent = Judge(("orders", Overview(capacity: 8), 2 * Interval + TimeSpan.FromSeconds(1)));

        Assert.Equal(HealthStatus.Healthy, beating.Status);
        Assert.Equal(HealthStatus.Unhealthy, silent.Status);
        Assert.Equal(
            "A worker stopped heartbeating: the worker for namespace 'orders' has had no heartbeat answered for 91 s",
            silent.Description
        );
        Assert.Equal(8L, silent.Data["executorCapacity"]);
    }

    [Fact]
    public void A_failure_reports_the_status_the_registration_asks_for()
    {
        var silent = ActaHealthCheck.Judge(HealthStatus.Degraded, [("orders", Overview(capacity: 8), 3 * Interval)], Interval);

        Assert.Equal(HealthStatus.Degraded, silent.Status);
    }

    [Fact]
    public void Each_namespace_is_judged_alone_and_the_data_is_their_total()
    {
        var result = Judge(
            (
                "orders",
                Overview(
                    ready: 2,
                    oldestReadyAge: 5,
                    executing: 1,
                    failed: 1,
                    alerts: 2,
                    capacity: 8,
                    scheduleLag: 30,
                    dead: 1,
                    stale: 2,
                    dueSoon: 3
                ),
                TimeSpan.FromSeconds(3)
            ),
            (
                "billing",
                Overview(
                    ready: 3,
                    oldestReadyAge: 400,
                    executing: 4,
                    failed: 2,
                    alerts: 3,
                    capacity: 4,
                    scheduleLag: 20,
                    dead: 4,
                    stale: 5,
                    dueSoon: 6
                ),
                TimeSpan.FromSeconds(3)
            )
        );

        Assert.Equal(HealthStatus.Degraded, result.Status);
        Assert.Equal("Work is not moving: the oldest due job has waited 400 s in namespace 'billing'", result.Description);
        Assert.Equal(5L, result.Data["readyCount"]);
        Assert.Equal(5L, result.Data["executingCount"]);
        Assert.Equal(3L, result.Data["failedCount"]);
        Assert.Equal(5L, result.Data["unresolvedAlertCount"]);
        Assert.Equal(5L, result.Data["deadWorkerCount"]);
        Assert.Equal(7L, result.Data["staleWorkerCount"]);
        Assert.Equal(9L, result.Data["dueSoonScheduleCount"]);
        Assert.Equal(12L, result.Data["executorCapacity"]);
        Assert.Equal(400L, result.Data["oldestReadyAgeSeconds"]);
        Assert.Equal(30L, result.Data["scheduleLagSeconds"]);
    }

    [Fact]
    public async Task A_host_with_no_worker_reads_the_whole_ledger_once_and_is_never_failed_for_having_none()
    {
        var session = new ScriptedSession(_ => Overview(ready: 1, oldestReadyAge: 2, executing: 1, capacity: 8));
        await using var services = session.Services();

        var result = await CheckAsync(services);

        Assert.Equal(HealthStatus.Healthy, result.Status);
        Assert.Null(Assert.Single(session.Calls).Get(ActaSchema.Namespace.NamespaceName));
    }

    [Fact]
    public async Task A_worker_host_reads_its_own_namespace()
    {
        var session = new ScriptedSession(_ => Overview(capacity: 8));
        await using var services = session.Services(j =>
        {
            j.OverrideNamespace<TestJobs.TestJobsManifest>("orders");
            j.AddWorker<TestJobs.TestJobsManifest>();
        });

        var result = await CheckAsync(services);

        // A worker that has not started has no silence to judge.
        Assert.Equal(HealthStatus.Healthy, result.Status);
        Assert.Equal("orders", Assert.Single(session.Calls).Get(ActaSchema.Namespace.NamespaceName));
    }

    [Fact]
    public async Task A_ledger_that_does_not_answer_fails_the_check_with_the_error()
    {
        var fault = new InvalidOperationException("synthetic connection refused");
        await using var services = new ScriptedSession(_ => throw fault).Services();

        var result = await CheckAsync(services);

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Equal("The ledger did not answer.", result.Description);
        Assert.Same(fault, result.Exception);
    }

    [Fact]
    public async Task A_hub_is_healthy_and_reads_nothing()
    {
        var services = new ServiceCollection();
        services.AddActa(j => j.AddLedger("us", l => l.UseApi("https://us.internal/acta/api")));
        await using var provider = services.BuildServiceProvider();

        var result = await CheckAsync(provider);

        Assert.Equal(HealthStatus.Healthy, result.Status);
        Assert.Equal("This host has no ledger of its own.", result.Description);
    }

    [Fact]
    public async Task AddActaHealthChecks_puts_the_check_on_the_hosts_list_with_its_tags_and_failure_status()
    {
        var down = false;
        var fault = new InvalidOperationException("synthetic connection refused");
        var session = new ScriptedSession(_ => down ? throw fault : Overview(capacity: 8));
        var services = new ServiceCollection();
        services.AddLogging();
        // Before AddActa on purpose: the check resolves Acta when it runs, not when it is added.
        services.AddActaHealthChecks(failureStatus: HealthStatus.Degraded, tags: ["ready"]);
        services.AddActa(j => j.UseSqlite(static options => options.ConnectionString = "Data Source=:memory:"));
        services.Replace(ServiceDescriptor.Singleton<IDbSession>(session));
        await using var provider = services.BuildServiceProvider();
        var health = provider.GetRequiredService<HealthCheckService>();

        var up = (await health.CheckHealthAsync(Ct)).Entries["acta"];
        down = true;
        var failed = (await health.CheckHealthAsync(Ct)).Entries["acta"];

        Assert.Equal(HealthStatus.Healthy, up.Status);
        Assert.Equal(["ready"], up.Tags);
        Assert.Equal(8L, up.Data["executorCapacity"]);
        Assert.Equal(HealthStatus.Degraded, failed.Status);
        Assert.Same(fault, failed.Exception);
    }

    private static HealthCheckResult Judge(
        params (string? JobNamespace, GetOverviewResponse Overview, TimeSpan? HeartbeatSilence)[] scopes
    ) => ActaHealthCheck.Judge(HealthStatus.Unhealthy, scopes, Interval);

    private static Task<HealthCheckResult> CheckAsync(IServiceProvider services)
    {
        var check = new ActaHealthCheck(
            services.GetRequiredService<IJobs>(),
            services.GetServices<WorkerRuntime>(),
            services.GetRequiredService<IOptions<JobsOptions>>()
        );
        var registration = new HealthCheckRegistration(ActaHealthCheck.Name, check, failureStatus: null, tags: null);
        return check.CheckHealthAsync(new HealthCheckContext { Registration = registration }, Ct);
    }

    private static GetOverviewResponse Overview(
        long ready = 0,
        long? oldestReadyAge = null,
        long executing = 0,
        long failed = 0,
        long alerts = 0,
        long criticalAlerts = 0,
        long capacity = 0,
        long? scheduleLag = null,
        long dead = 0,
        long stale = 0,
        long dueSoon = 0
    ) =>
        new(
            ReadyCount: ready,
            OldestReadyAgeSeconds: oldestReadyAge,
            ExecutingCount: executing,
            FailedCount: failed,
            UnresolvedAlertCount: alerts,
            UnresolvedCriticalAlertCount: criticalAlerts,
            DeadWorkerCount: dead,
            StaleWorkerCount: stale,
            DueSoonScheduleCount: dueSoon,
            ExecutorCapacity: capacity,
            ScheduleLagSeconds: scheduleLag
        );
}
