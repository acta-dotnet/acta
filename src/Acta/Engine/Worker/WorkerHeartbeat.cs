using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Acta;

/// <summary>
/// The worker heartbeat loop. Every <see cref="JobsAdvancedOptions.HeartbeatInterval"/> one call stamps <c>last_seen_at_utc</c>
/// and renews every lock hold and execution lease this process holds, so a leased row nothing holds lapses to recovery; it
/// re-arms a renewed attempt's deadline, cancels one the refresh drops, and re-overlays a changed catalog. A renewal the
/// store does not answer moves no deadline and is asked again within a quarter of the interval. The same call takes the
/// namespace's recovery pass when it is due, moving it one lease on, and this worker runs <see cref="RecoveryPass"/> beside
/// the loop: one worker per pass, a busy worker still sweeps, and one that dies mid-pass holds nothing back.
/// </summary>
internal sealed class WorkerHeartbeat(
    WorkersOperations workers,
    DefinitionsOperations definitions,
    IOptions<JobsOptions> options,
    WorkerContext context,
    InFlightJobRegistry registry,
    RecoveryPass recoveryPass,
    ILogger log,
    ActaMetrics? metrics = null,
    TimeProvider? time = null
)
{
    /// <summary>Paces the loop and nothing else: lease deadlines and <see cref="Silence"/> read <see cref="Stopwatch"/>.</summary>
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly TimeSpan _interval = options.Value.Advanced.HeartbeatInterval;
    private readonly int _leaseTtlSeconds = options.Value.Advanced.LeaseTtlSeconds;
    private readonly TimeSpan _leaseRunway = InFlightJob.LeaseRunway(options.Value);

    // How long one beat waits, in all, for the rows every skipping ask found held.
    private readonly TimeSpan _skippedRenewalWait = options.Value.Advanced.HeartbeatInterval / 4;

    // The recovery passes this loop took, chained so one runs at a time; the beat never waits on one.
    private Task _recovery = Task.CompletedTask;

    // The namespace's newest definitions.modified_at_utc at the last overlay. Touched only under the tick gate.
    private DateTime? _definitionsModifiedAtUtc;
    private readonly ActaLog.NonThrowingLogger _log = new(log);

    // Stopwatch timestamp of the last beat the store answered, or of the loop's start; zero before either.
    private long _answeredAt;

    /// <summary>
    /// How long since the store last answered a beat, or since the loop began with none answered yet; null before
    /// either. The host's health check reads it.
    /// </summary>
    public TimeSpan? Silence
    {
        get
        {
            var answeredAt = Volatile.Read(ref _answeredAt);
            return answeredAt == 0 ? null : Stopwatch.GetElapsedTime(answeredAt);
        }
    }

    /// <summary>
    /// Set once when the runtime begins a graceful drain. Every subsequent lease refresh then flips
    /// the worker Active to Draining (idempotent once Draining), so the draining phase is visible
    /// without a dedicated routine. Volatile: written from the host's StopAsync thread, read on the
    /// heartbeat loop.
    /// </summary>
    private volatile bool _draining;

    /// <summary>
    /// Serializes TickAsync: the heartbeat loop and StampDrainingAsync's immediate stamp can fire
    /// concurrently, and a tick must not race itself (double lease extends, double feed).
    /// </summary>
    private readonly SemaphoreSlim _tickGate = new(1, 1);

    public async Task RunAsync(CancellationToken ct)
    {
        Volatile.Write(ref _answeredAt, Stopwatch.GetTimestamp());
        try
        {
            // The first beat runs at once, so last_seen is stamped at startup. Both instants count from the loop's start:
            // when the beat under way started, and when the last one the store answered did.
            var origin = _time.GetTimestamp();
            var (startedAt, answeredAt) = (TimeSpan.Zero, TimeSpan.Zero);
            while (true)
            {
                // A beat that throws has renewed its leases, since a renewal that fails answers false.
                var answered = true;
                try
                {
                    answered = await TickAsync(takeRecovery: true, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    ActaLog.HeartbeatTickFailed(_log, ex);
                }

                // An answered beat is followed by the next an interval after it started. While the store does not
                // answer, a beat starts at every quarter of the interval counted from the last answered start: the
                // first renewal after an outage comes sooner, and the beat an interval on is still started. A call
                // that outlasts its pause is followed at once. The quarter rounds down: four that passed the interval
                // would bring a second beat right after the one that starts it.
                answeredAt = answered ? startedAt : answeredAt;
                var period = answered ? _interval : TimeSpan.FromTicks(_interval.Ticks / 4);
                var due = startedAt + period - TimeSpan.FromTicks((startedAt - answeredAt).Ticks % period.Ticks);
                var pause = due - _time.GetElapsedTime(origin);
                if (pause > TimeSpan.Zero)
                {
                    await Task.Delay(pause, _time, ct);
                }
                else
                {
                    // A store that fails without yielding would otherwise never return to the caller that started the loop.
                    await Task.Yield();
                }

                // A timer can fire a little early. The beat then counts as started when it was due, or a second beat
                // would follow it at that instant.
                var now = _time.GetElapsedTime(origin);
                startedAt = due > now ? due : now;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Normal shutdown.
        }
        finally
        {
            await _recovery.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    /// <summary>
    /// Enters in-memory draining mode without I/O: every subsequent lease refresh flips the worker Active
    /// to Draining. <see cref="StampDrainingAsync"/> performs the immediate persistence pass separately so
    /// the host can bound and parallelize it. In-flight leases keep being extended through the drain.
    /// </summary>
    public void BeginDrain() => _draining = true;

    /// <summary>
    /// Immediately persists the already-entered draining state, answering whether the store answered as
    /// <see cref="TickAsync(CancellationToken)"/> does; true with nothing to stamp.
    /// </summary>
    public Task<bool> StampDrainingAsync(CancellationToken ct) => TickAsync(takeRecovery: false, ct);

    /// <summary>
    /// One worker-heartbeat pass: renew the leases of the executions this process holds, re-arm each still-owned
    /// entry's lease deadline and cancel any the refresh authoritatively dropped, then re-overlay the catalog
    /// when it changed. The deterministic single-shot tests drive via WorkerRuntime.RunHeartbeatOnceAsync; it takes no
    /// recovery pass, which only the loop does. It answers whether the store answered: a failed renewal moves no deadline
    /// and re-reads no catalog until the next beat.
    /// </summary>
    public Task<bool> TickAsync(CancellationToken ct) => TickAsync(takeRecovery: false, ct);

    private async Task<bool> TickAsync(bool takeRecovery, CancellationToken ct)
    {
        await _tickGate.WaitAsync(ct);
        try
        {
            // Snapshot the registry BEFORE the extend queries run, and judge only that snapshot. An entry
            // present here was registered after its claim committed, so an extend query that starts
            // afterwards sees its row; an entry registered mid-tick is judged on the next tick, where
            // judging it now would find it unanswered and wrongly cancel it. Judging an entry removed
            // meanwhile is harmless: the registry disposes it after removing it, so a late Cancel() or
            // ArmLease() lands on a token nothing reads anymore or a disposed source, which both swallow.
            var snapshot = registry.Snapshot().Select(entry => (Entry: entry, Locks: entry.HeldLocks)).ToArray();
            // A handler that ignores its token cannot be stopped, and it keeps its lease and locks, since the body they
            // guard is still running. It is named here once instead, for whoever must restart the process.
            foreach (var (entry, _) in snapshot)
            {
                if (entry.OutranTimeout(_leaseRunway))
                {
                    // Named from the catalog: the entry takes its descriptor when the handler returns, and this one has not.
                    var name = context.DescriptorByDefinitionId.GetValueOrDefault(entry.Claim.DefinitionId)?.JobName ?? "?";
                    ActaLog.HandlerIgnoredTimeout(_log, name, entry.Claim.JobRef.ToString());
                }
            }

            List<(long JobId, long ExecutionNumber)> held = [.. snapshot.Select(pair => pair.Entry.Key)];
            List<LockToken> heldLocks = [.. snapshot.SelectMany(pair => pair.Locks)];

            // Renew the held leases and locks. Capture the request-start
            // BEFORE the call: the store stamps the renewed expiry no earlier than this instant, so
            // requestStart + TTL is a conservative lower bound on when the lease actually lapses (unlike
            // a post-response `now + TTL`, which overestimates the lease by the round-trip latency). The renewal
            // is not deadline-critical, so it is not bounded here beyond the caller's ct.
            // A row another transaction held is still owned but was not renewed, so it stays live without
            // moving its deadline.
            var renewRequestedAt = Stopwatch.GetTimestamp();
            HashSet<(long JobId, long ExecutionNumber)> live = [];
            HashSet<(long JobId, long ExecutionNumber)> renewed = [];
            HashSet<Guid> renewedHolds = [];
            DateTime? definitionsModifiedAtUtc = null;
            try
            {
                // A draining worker takes no new pass: it is about to stop, and the pass would hold up its exit.
                int? recoveryInterval = takeRecovery && context.RunsRecovery && !_draining ? _leaseTtlSeconds : null;
                if (context.WorkerId is { } workerId)
                {
                    var answer = await workers.ExtendWorkerLeasesAsync(
                        new ExtendWorkerLeasesCommand(workerId, _leaseTtlSeconds, _draining, held, heldLocks, recoveryInterval),
                        ct
                    );
                    if (answer.RecoveryClaimed)
                    {
                        RunRecovery(ct);
                    }
                    renewedHolds.UnionWith(answer.RenewedHoldTokens);
                    definitionsModifiedAtUtc = answer.DefinitionsModifiedAtUtc;
                    foreach (var lease in answer.Leases)
                    {
                        live.Add((lease.JobId, lease.ExecutionNumber));
                        if (lease.Renewed)
                        {
                            renewed.Add((lease.JobId, lease.ExecutionNumber));
                        }
                    }
                    await RenewSkippedAsync(workerId, answer.Leases, renewed, ct);
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // A transient store fault: a definitive loss cannot be told from a blip, so the beat moves no
                // deadline and reads no catalog, and the deadlines cancel if the outage outlasts them. A fault
                // at shutdown (ct cancelled) is not caught here: it flows to the loop's cancellation handling.
                ActaLog.LeaseExtensionFailed(_log, ex);
                return false;
            }

            FeedLeases(snapshot, live, renewed, renewedHolds, renewRequestedAt);
            if (definitionsModifiedAtUtc != _definitionsModifiedAtUtc)
            {
                await OverlayDefinitionsAsync(ct);
                _definitionsModifiedAtUtc = definitionsModifiedAtUtc;
            }

            Volatile.Write(ref _answeredAt, Stopwatch.GetTimestamp());
            return true;
        }
        finally
        {
            _tickGate.Release();
        }
    }

    /// <summary>How many times one beat asks again for held rows another transaction had locked.</summary>
    internal const int SkippedRenewalRetries = 8;

    /// <summary>The pause before each ask again: longer than a fenced handler write holds its job's row.</summary>
    internal static readonly TimeSpan SkippedRenewalPause = TimeSpan.FromMilliseconds(25);

    /// <summary>
    /// Asks again, a few times within this beat, for the held rows the renewal skipped, each ask skipping locked rows
    /// like the first, then once more with a renewal that waits for the row. Every handler write holds its job's row
    /// until it commits, and a child's landing holds its parent's (docs/sql-internals.md, "Execution fence"), so a
    /// handler that writes or whose children land without a gap would otherwise lose beat after beat until its lease
    /// deadline stopped it. The waits end together after a quarter of a beat; a fault is the tick's, which then
    /// moves nothing.
    /// </summary>
    private async Task RenewSkippedAsync(
        int workerId,
        IReadOnlyList<ExtendWorkerLeasesLease> leases,
        HashSet<(long JobId, long ExecutionNumber)> renewed,
        CancellationToken ct
    )
    {
        List<(long JobId, long ExecutionNumber)> skipped = [.. leases.Where(l => !l.Renewed).Select(l => (l.JobId, l.ExecutionNumber))];
        for (var retry = 0; retry < SkippedRenewalRetries && skipped.Count > 0; retry++)
        {
            await Task.Delay(SkippedRenewalPause, ct);
            var again = await workers.ExtendWorkerLeasesAsync(
                new ExtendWorkerLeasesCommand(workerId, _leaseTtlSeconds, _draining, skipped, []),
                ct
            );
            skipped.Clear();
            foreach (var lease in again.Leases)
            {
                if (lease.Renewed)
                {
                    renewed.Add((lease.JobId, lease.ExecutionNumber));
                }
                else
                {
                    skipped.Add((lease.JobId, lease.ExecutionNumber));
                }
            }
        }

        if (skipped.Count == 0)
        {
            return;
        }

        // A row held at every ask is held without a gap: its handler writes back to back, or its children land in a
        // stream, each landing holding its parent's row. A renewal that waits takes its turn behind them.
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        wait.CancelAfter(_skippedRenewalWait);
        foreach (var (jobId, executionNumber) in skipped)
        {
            var command = new ExtendJobLeaseCommand(workerId, _leaseTtlSeconds, jobId, executionNumber);
            try
            {
                if ((await workers.ExtendJobLeaseAsync(command, wait.Token)).Renewed)
                {
                    renewed.Add((jobId, executionNumber));
                }
            }
            catch (OperationCanceledException) when (wait.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                // Still held when the wait ran out: the row stays live and unrenewed, and the next beat asks again.
                return;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // The database ended this wait first, by a lock, statement or command timeout of its own. The row gets
                // the same answer, and the beat keeps what it renewed: thrown on, this would move no deadline at all.
                ActaLog.LeaseExtensionFailed(_log, ex);
            }
        }
    }

    /// <summary>
    /// Runs the pass this loop's call took, after any earlier one, on a task of its own. A pass that fails waits out
    /// the interval its call already moved, like any worker's; a hard stop cancels it, and the next pass falls to
    /// whichever worker takes it when it comes due.
    /// </summary>
    private void RunRecovery(CancellationToken ct)
    {
        if (context.NamespaceId is not { } namespaceId)
        {
            return;
        }

        var namespaceName = context.WorkerRegistration.NamespaceName;
        var previous = _recovery;
        _recovery = Task.Run(
            async () =>
            {
                // An earlier pass's fault is its own: this pass runs regardless.
                await previous.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                var outcome = "completed";
                try
                {
                    await recoveryPass.RunAsync(namespaceId, namespaceName, releasedWorkerIds: null, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    // A hard stop; the next pass falls to whichever worker takes it.
                    return;
                }
                catch (Exception ex)
                {
                    outcome = "failed";
                    ActaLog.RecoveryPassFailed(_log, ex, namespaceName);
                }

                metrics?.RecordRecoveryPass(namespaceName, outcome);
            },
            CancellationToken.None
        );
    }

    /// <summary>
    /// Re-reads the namespace's catalog: re-overlays the effective policy onto the live descriptors, so an operator
    /// override edited in the dashboard reaches the hot path (backoff, timeout, deadline, retention, max attempts, alerts), and
    /// records the retired definitions, so a retire stops their jobs, both within one heartbeat and no restart required.
    /// Runs only when the namespace's newest definition stamp moved, which every write of a definition moves.
    /// </summary>
    private async Task OverlayDefinitionsAsync(CancellationToken ct)
    {
        if (context.NamespaceId is not { } namespaceId)
        {
            return;
        }

        var ns = context.WorkerRegistration.NamespaceName;
        var catalog = (await definitions.ListDefinitionContractsAsync(namespaceId, ct)).Contracts;
        foreach (var c in catalog)
        {
            if (context.DescriptorByDefinitionId.TryGetValue(c.DefinitionId, out var descriptor))
            {
                context.DescriptorByDefinitionId[c.DefinitionId] = EffectivePolicyOverlay.Apply(descriptor, c.Effective);
            }
        }
        context.ReplaceRetiredDefinitions(
            catalog.Where(c => c.Status == DefinitionStatus.Retired).ToDictionary(c => c.DefinitionId, c => c.Effective.JobRetentionSeconds)
        );
        MeterConsistencyCheck.Check(ns, catalog, _log);
    }

    /// <summary>
    /// For each entry in the pre-extend snapshot, matched on job and execution: an execution the refresh dropped
    /// (operator cancel, a stolen or reclaimed lease, or the job claimed again) is cancelled now unless it is
    /// Finalizing, where the completion write's compare-and-swap decides; an entry still holding a lock the call did
    /// not renew is cancelled; otherwise each renewed hold and a renewed lease move their deadlines from the request
    /// start, and a row skipped because another transaction held it keeps its deadline.
    /// </summary>
    private void FeedLeases(
        (InFlightJob Entry, IReadOnlyCollection<LockToken> Locks)[] snapshot,
        HashSet<(long JobId, long ExecutionNumber)> live,
        HashSet<(long JobId, long ExecutionNumber)> renewed,
        HashSet<Guid> renewedHolds,
        long renewRequestedAt
    )
    {
        var runway = _leaseRunway - Stopwatch.GetElapsedTime(renewRequestedAt);
        var ns = context.WorkerRegistration.NamespaceName;
        foreach (var (entry, locks) in snapshot)
        {
            if (!live.Contains(entry.Key) && entry.State != InFlightJobState.Finalizing)
            {
                entry.Cancel();
                continue;
            }

            // Holds are matched by token, so a stale hold on a key another attempt of this process now holds counts as
            // lost. A lock the handler released while the renewal was in flight is no longer held, so only a lock it
            // still relies on, now taken by another holder, ends its critical section.
            if (locks.Any(token => !renewedHolds.Contains(token.HoldToken) && entry.Holds(token)))
            {
                entry.Cancel();
                if (_log.IsEnabled(LogLevel.Warning))
                {
                    ActaLog.HeldLockLost(_log, entry.Claim.JobRef.ToString());
                }
                continue;
            }

            entry.ConfirmLocks(locks, runway);
            if (renewed.Contains(entry.Key))
            {
                var headroom = entry.LeaseHeadroom;
                entry.ArmLease(runway);
                if (headroom is { } value)
                {
                    metrics?.RecordLeaseHeadroom(ns, value);
                }
            }
        }
    }
}
