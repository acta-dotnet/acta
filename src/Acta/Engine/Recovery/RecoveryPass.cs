using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Acta;

/// <summary>
/// One recovery pass, and the only implementation of one: the worker heartbeat that takes a pass and the test host's recovery
/// drive both call it, so neither models recovery differently. Three steps in order: <c>mark_dead_workers</c> sweeps all
/// namespaces, retiring <c>workers</c> rows whose process stopped heartbeating past <c>JobsOptions.Advanced.WorkerDeadAfter</c>;
/// then, on the firing namespace only, <c>reclaim_stuck_jobs</c> recovers jobs whose lease expired past the heartbeat
/// margin and releases the Blocked member of a stranded lane, and the child-latch backstop re-raises terminal statuses
/// lost to a crash. Worker <c>last_seen</c> and per-job lease expiry are independent signals, so the order is not otherwise load-bearing.
/// </summary>
internal sealed class RecoveryPass(
    SignalsOperations signals,
    WorkersOperations workers,
    ExecutionOperations execution,
    IOptions<JobsOptions> options,
    WorkerWakeupPublisher wakeupPublisher,
    ILogger<RecoveryPass>? log = null
)
{
    /// <summary>
    /// How long past its own expiry a silent worker is left: this host's dead-after window less its lease, so a worker
    /// of the same options is marked the window after its last heartbeat. The window is taken at its ceiling, because
    /// the boundary is a promise to the worker: flooring a fractional one (a 45.1s heartbeat derives 315.7s) would
    /// tombstone a live worker up to a second early.
    /// </summary>
    private readonly int _deadPastExpirySeconds =
        (int)Math.Ceiling(options.Value.Advanced.WorkerDeadAfter.TotalSeconds) - options.Value.Advanced.LeaseTtlSeconds;

    /// <summary>Logging is optional in a host, as for the rest of the engine: without it the pass writes nothing.</summary>
    private readonly ILogger _log = (ILogger?)log ?? NullLogger.Instance;

    /// <summary>
    /// Sweeps dead workers globally, then reclaims stuck jobs and raises stale child latches for
    /// <paramref name="namespaceId"/>. A pass that reclaimed jobs or repaired a lane publishes a wakeup:
    /// the rows are claimable - Ready, or Suspended on a deadline already past for the one arm that
    /// re-arms a resolved wait uncharged - and nothing else will announce them, so a live worker should
    /// pick them up without waiting out the safety poll. Answers what the pass changed, for the test host's recovery drive.
    /// <paramref name="releasedWorkerIds"/> are the workers the start released just before its pass.
    /// </summary>
    public async Task<(int DeadWorkersMarked, int ReclaimedJobs, int ReleasedChildLatches)> RunAsync(
        int namespaceId,
        string namespaceName,
        IReadOnlyList<int>? releasedWorkerIds,
        CancellationToken ct
    )
    {
        var deadWorkers = (await workers.MarkDeadWorkersAsync(_deadPastExpirySeconds, ct)).Marked;

        // A call reclaims one batch in its own transaction and answers the row to read on past, and the pass calls until
        // a call answers none; the cursor only moves forward, so the pass ends. It wakes and raises after each call, so
        // the first jobs back do not wait for the last.
        var reclaimed = 0;
        var repairedLanes = 0;
        var released = 0;
        ReclaimCursor? after = default(ReclaimCursor);
        while (after is { } cursor)
        {
            var batch = await execution.ReclaimStuckJobsAsync(namespaceId, releasedWorkerIds, cursor, ct);
            after = batch.Next;
            reclaimed += batch.Reclaimed;
            repairedLanes += batch.RepairedLanes;

            if (batch.Reclaimed > 0 || batch.RepairedLanes > 0)
            {
                await wakeupPublisher.WakeAsync(WorkerWakeupChannel.WorkerNamespace(namespaceName), WorkerWakeupReason.WorkAvailable, ct);
            }

            // A reclaim that spent a firing's budget settled it, which makes the schedules waiting on it due.
            if (batch.Reclaimed > 0)
            {
                await wakeupPublisher.WakeAsync(WorkerWakeupChannel.Admission(namespaceName), WorkerWakeupReason.WorkAvailable, ct);
            }

            // A budget-exhausted child landed Failed with no worker completion to raise its latch.
            foreach (var (childRef, parentId) in batch.FailedChildren)
            {
                if (await RaiseChildLatch.Run(signals, childRef, parentId, JobStatusCode.Failed, ct))
                {
                    released++;
                }
            }
        }

        if (deadWorkers > 0 || reclaimed > 0 || repairedLanes > 0)
        {
            // The rare event an operator tailing the log needs: a worker stopped heartbeating, or its work came back.
            ActaLog.RecoveryPassChangedWork(
                _log,
                namespaceName,
                $"dead workers marked (all namespaces): {deadWorkers}, jobs reclaimed: {reclaimed}, stranded lanes released: {repairedLanes}"
                    + (
                        reclaimed > 0
                            ? "; a reclaimed job's timeline records job.execution-orphaned, or job.failed on its last attempt"
                            : ""
                    )
            );
        }

        // Backstop for raises lost to a crash between a child's terminal landing and its follow-up
        // raise (and for latches re-armed after a state reset): re-raise the child's terminal status.
        foreach (var latch in (await execution.ListStaleJobChildLatchesAsync(namespaceId, ct)).Latches)
        {
            var raised = await RaiseChildLatch.Run(
                signals,
                latch.ChildJobRef,
                latch.ParentJobId,
                latch.ChildStatus ?? JobStatusCode.Failed,
                ct
            );
            if (raised)
            {
                released++;
            }
        }

        // A released parent may live in another namespace; only numeric ids are in scope here, so
        // wake every worker namespace.
        if (released > 0)
        {
            await wakeupPublisher.WakeAsync(WorkerWakeupChannel.AllWorkerNamespaces, WorkerWakeupReason.WorkAvailable, ct);
        }

        return (deadWorkers, reclaimed, released);
    }
}
