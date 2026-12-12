using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace Acta;

/// <summary>
/// The host's health check: one overview read for each namespace the host runs a worker for, or one of the whole
/// ledger on a host that runs none, judged in three levels. It fails when the ledger does not answer or a worker of
/// this host has gone two heartbeat intervals with no answered beat, is Degraded when work is not moving, and carries
/// the overview's numbers as data. A hub, which has no ledger of its own, is Healthy and reads nothing. Failed jobs
/// and open alerts are data and move no level.
/// </summary>
internal sealed class ActaHealthCheck(IJobs jobs, IEnumerable<WorkerRuntime> workers, IOptions<JobsOptions> options) : IHealthCheck
{
    /// <summary>The check's name among the host's health checks.</summary>
    public const string Name = "acta";

    /// <summary>How long the oldest due job may wait while nothing executes. The dashboard's overview judges by the same three limits.</summary>
    private const long StalledAfterSeconds = 60;

    /// <summary>How long the oldest due job may wait while other jobs execute.</summary>
    private const long SlowAfterSeconds = 300;

    /// <summary>How far the most overdue schedule may be behind.</summary>
    private const long ScheduleLagLimitSeconds = 300;

    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default)
    {
        if (jobs.Provider is null)
        {
            return HealthCheckResult.Healthy("This host has no ledger of its own.");
        }

        var scopes = new List<(string? JobNamespace, GetOverviewResponse Overview, TimeSpan? HeartbeatSilence)>();
        try
        {
            foreach (var worker in workers)
            {
                var overview = await jobs.Ledger.GetOverviewAsync(new GetOverviewQuery(worker.WorkerNamespaceName), ct);
                scopes.Add((worker.WorkerNamespaceName, overview, worker.HeartbeatSilence));
            }

            if (scopes.Count == 0)
            {
                scopes.Add((null, await jobs.Ledger.GetOverviewAsync(new GetOverviewQuery(), ct), null));
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return new HealthCheckResult(context.Registration.FailureStatus, "The ledger did not answer.", ex);
        }

        return Judge(context.Registration.FailureStatus, scopes, options.Value.Advanced.HeartbeatInterval);
    }

    /// <summary>The level for what was read: one entry per namespace, or one with no namespace for the whole ledger.</summary>
    internal static HealthCheckResult Judge(
        HealthStatus failureStatus,
        IReadOnlyList<(string? JobNamespace, GetOverviewResponse Overview, TimeSpan? HeartbeatSilence)> scopes,
        TimeSpan heartbeatInterval
    )
    {
        var data = Data([.. scopes.Select(scope => scope.Overview)]);
        var silent = scopes
            .Where(scope => scope.HeartbeatSilence > 2 * heartbeatInterval)
            .Select(scope =>
                $"the worker for namespace '{scope.JobNamespace}' has had no heartbeat answered for {(long)scope.HeartbeatSilence!.Value.TotalSeconds} s"
            )
            .ToArray();
        if (silent.Length > 0)
        {
            return new HealthCheckResult(failureStatus, "A worker stopped heartbeating: " + string.Join("; ", silent), data: data);
        }

        var stalls = scopes
            .SelectMany(scope =>
                Stalls(scope.Overview).Select(stall => scope.JobNamespace is null ? stall : $"{stall} in namespace '{scope.JobNamespace}'")
            )
            .ToArray();
        return stalls.Length > 0
            ? HealthCheckResult.Degraded("Work is not moving: " + string.Join("; ", stalls), data: data)
            : HealthCheckResult.Healthy(data: data);
    }

    /// <summary>
    /// What is not moving in one overview. A due job is one <see cref="GetOverviewResponse.OldestReadyAgeSeconds"/>
    /// counts, so a job that waits for a later time with no worker alive is no stall.
    /// </summary>
    private static IEnumerable<string> Stalls(GetOverviewResponse overview)
    {
        if (overview.OldestReadyAgeSeconds is { } age)
        {
            if (overview.ExecutorCapacity == 0)
            {
                yield return "due jobs with no live worker";
            }
            else if (age > StalledAfterSeconds && overview.ExecutingCount == 0)
            {
                yield return $"the oldest due job has waited {age} s with nothing executing";
            }
            else if (age > SlowAfterSeconds)
            {
                yield return $"the oldest due job has waited {age} s";
            }
        }

        if (overview.ScheduleLagSeconds is { } lag && lag > ScheduleLagLimitSeconds)
        {
            yield return $"a schedule is {lag} s overdue";
        }
    }

    /// <summary>The overview's numbers under their HTTP names: counts summed over the namespaces read, ages the longest, an age absent when none.</summary>
    private static Dictionary<string, object> Data(GetOverviewResponse[] overviews)
    {
        var data = new Dictionary<string, object>
        {
            ["readyCount"] = overviews.Sum(overview => overview.ReadyCount),
            ["executingCount"] = overviews.Sum(overview => overview.ExecutingCount),
            ["failedCount"] = overviews.Sum(overview => overview.FailedCount),
            ["unresolvedAlertCount"] = overviews.Sum(overview => overview.UnresolvedAlertCount),
            ["unresolvedCriticalAlertCount"] = overviews.Sum(overview => overview.UnresolvedCriticalAlertCount),
            ["deadWorkerCount"] = overviews.Sum(overview => overview.DeadWorkerCount),
            ["staleWorkerCount"] = overviews.Sum(overview => overview.StaleWorkerCount),
            ["dueSoonScheduleCount"] = overviews.Sum(overview => overview.DueSoonScheduleCount),
            ["executorCapacity"] = overviews.Sum(overview => overview.ExecutorCapacity),
        };
        if (overviews.Max(overview => overview.OldestReadyAgeSeconds) is { } oldestReadyAge)
        {
            data["oldestReadyAgeSeconds"] = oldestReadyAge;
        }

        if (overviews.Max(overview => overview.ScheduleLagSeconds) is { } scheduleLag)
        {
            data["scheduleLagSeconds"] = scheduleLag;
        }

        return data;
    }
}
