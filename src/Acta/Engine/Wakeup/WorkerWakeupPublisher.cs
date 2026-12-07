using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Acta;

/// <summary>
/// The publish-side seam every waking call site uses, never <see cref="IWorkerWakeup"/> directly. It centralizes what
/// no transport can be trusted to promise: a wake never breaks its caller (every failure, the caller's own
/// cancellation and a throwing metric listener or logger included, is caught), and publish metrics are recorded once
/// here so a swapped transport cannot skew them. Every wake is published after its durable mutation committed, so
/// surfacing a failure would report one for an operation that succeeded; delivery is best-effort and waiters keep a
/// poll floor. The wait side (claim loops, completion waits) consumes <see cref="IWorkerWakeup"/> directly.
/// </summary>
internal sealed class WorkerWakeupPublisher(IWorkerWakeup wakeup, ILogger<WorkerWakeupPublisher>? log = null, ActaMetrics? metrics = null)
{
    private readonly ILogger _log = (ILogger?)log ?? NullLogger.Instance;

    /// <summary>
    /// Wakes job-completion waiters for <paramref name="jobId"/>, bypassing channel string formatting when only the
    /// in-process wake transport is active.
    /// </summary>
    public ValueTask WakeJobCompletionAsync(long jobId, CancellationToken ct = default)
    {
        if (wakeup is InProcessWakeup inProcess)
        {
            try
            {
                metrics?.RecordWakeupPublish(null, "job-completion", "job-finished");
                if (inProcess.HasJobWaiters)
                {
                    inProcess.WakeJob(jobId);
                }
            }
            catch (Exception ex)
            {
                try
                {
                    metrics?.RecordWakeupPublishFailure(null, "job-completion", "job-finished", ex.GetType().Name);
                    ActaLog.WakePublishFailed(_log, ex, WorkerWakeupChannel.JobCompletion(jobId).Name);
                }
                catch (Exception) { }
            }
            return ValueTask.CompletedTask;
        }

        return WakeAsync(WorkerWakeupChannel.JobCompletion(jobId), WorkerWakeupReason.JobFinished, ct);
    }

    public async ValueTask WakeAsync(WorkerWakeupChannel channel, WorkerWakeupReason reason, CancellationToken ct = default)
    {
        try
        {
            metrics?.RecordWakeupPublish(NamespaceTag(channel), ChannelTag(channel.Kind), ReasonTag(reason));
            await wakeup.WakeAsync(channel, reason, ct);
        }
        catch (Exception ex)
        {
            try
            {
                metrics?.RecordWakeupPublishFailure(NamespaceTag(channel), ChannelTag(channel.Kind), ReasonTag(reason), ex.GetType().Name);
                ActaLog.WakePublishFailed(_log, ex, channel.Name);
            }
            catch (Exception)
            {
                // A log sink that throws costs this wake its diagnostics, never its caller's follow-up: a cancel
                // walks its descendants after this returns.
            }
        }
    }

    /// <summary>
    /// Stable low-cardinality tag values are not derived from enum display text, so an enum rename
    /// cannot silently rename an operator-facing metric dimension. Job-completion channels omit the
    /// namespace tag because a per-job value would explode tag cardinality. A namespace name holds no
    /// colon, so it is what follows the last one in a claim loop's or an admitter's channel.
    /// </summary>
    internal static string? NamespaceTag(WorkerWakeupChannel channel) =>
        channel.Kind switch
        {
            WorkerWakeupChannelKind.WorkerNamespace => channel.Name[(channel.Name.LastIndexOf(':') + 1)..],
            WorkerWakeupChannelKind.AllWorkerNamespaces => WorkerWakeupChannel.AllWorkerNamespacesName,
            _ => null,
        };

    internal static string ChannelTag(WorkerWakeupChannelKind kind) =>
        kind switch
        {
            WorkerWakeupChannelKind.WorkerNamespace => "worker-namespace",
            WorkerWakeupChannelKind.AllWorkerNamespaces => "all-worker-namespaces",
            WorkerWakeupChannelKind.JobCompletion => "job-completion",
            _ => "unknown",
        };

    internal static string ReasonTag(WorkerWakeupReason reason) =>
        reason switch
        {
            WorkerWakeupReason.WorkAvailable => "work-available",
            WorkerWakeupReason.HorizonChanged => "horizon-changed",
            WorkerWakeupReason.JobFinished => "job-finished",
            _ => "unknown",
        };

    internal static string WaitResultTag(WorkerWakeupWaitStatus result) =>
        result switch
        {
            WorkerWakeupWaitStatus.Signaled => "signaled",
            WorkerWakeupWaitStatus.TimedOut => "timed-out",
            _ => "unknown",
        };
}
