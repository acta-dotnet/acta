using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Acta;

/// <summary>
/// Owns the <c>Acta</c> meter and its instruments, a process-wide singleton: one execution measurement per durable
/// completion in <see cref="Acta.WorkerFinalizer"/>, one claim measurement per claim attempt in
/// <see cref="Acta.WorkerClaimer"/>, the scheduling decisions and lag of each <see cref="Acta.ScheduleAdmitter"/> pass,
/// and the live in-flight count. Counters are additive, so no running totals are kept in process. Tag keys and values
/// are the operator-facing metric surface, pinned by <c>ActaMetricsTests</c> and kept low-cardinality (namespace,
/// job_name, outcome, reason, result, state, decision, from); the unbounded job id and execution number stay off metrics.
/// </summary>
internal sealed class ActaMetrics : IDisposable
{
    public const string MeterName = "Acta";

    /// <summary>
    /// Exposed so tests can scope a MeterListener to THIS instance's meter; same-named meters from
    /// parallel test hosts would otherwise cross-capture identical instrument/tag measurements.
    /// </summary>
    internal Meter Meter { get; }

    private readonly Counter<long> _executions;
    private readonly Histogram<double> _executionDurationMs;
    private readonly Counter<long> _claims;
    private readonly Histogram<double> _claimDurationMs;
    private readonly Counter<long> _steps;
    private readonly Counter<long> _lockReleaseFailures;
    private readonly Counter<long> _alertProjectionSkips;
    private readonly Counter<long> _wakeupPublishes;
    private readonly Counter<long> _wakeupPublishFailures;
    private readonly Counter<long> _wakeupWaits;
    private readonly UpDownCounter<long> _unsettledCompletions;
    private readonly Histogram<int> _completionBatches;
    private readonly Counter<long> _recoveryPasses;
    private readonly Counter<long> _fencedAttempts;
    private readonly Histogram<double> _leaseHeadroomMs;
    private readonly Histogram<double> _alertLagSeconds;
    private readonly Counter<long> _scheduleDecisions;
    private readonly Histogram<double> _scheduleLagMs;
    private readonly Histogram<double> _scheduleDueAgeSeconds;
    private readonly Histogram<double> _schedulePassMs;
    private readonly Counter<long> _scheduleStaleGroups;
    private readonly Histogram<double> _firingStartDelayMs;

    /// <summary>
    /// Each worker registers its namespace's live in-flight count by state; the observable gauge reads them
    /// on collection. Reading live state beats a running total that can drift on a crash.
    /// </summary>
    private readonly List<(string Namespace, Func<InFlightJobState, int> LiveCount)> _inFlightSources = [];

    // The state tag's values, kept off ToString() so an enum rename cannot rename an operator-facing dimension.
    private static readonly (InFlightJobState State, string Tag)[] InFlightStates =
    [
        (InFlightJobState.Claimed, "claimed"),
        (InFlightJobState.Executing, "executing"),
        (InFlightJobState.Finalizing, "finalizing"),
    ];

    private readonly LedgerRegistry? _ledgers;

    public ActaMetrics(LedgerRegistry? ledgers = null)
    {
        _ledgers = ledgers;
        Meter = new Meter(MeterName);
        _executions = Meter.CreateCounter<long>("acta.executions", "{execution}", "Completed job executions, tagged by outcome.");
        _executionDurationMs = Meter.CreateHistogram<double>("acta.executions.duration", "ms", "Handler execution duration.");
        _claims = Meter.CreateCounter<long>("acta.claims", "{claim}", "Job claim attempts, tagged by result.");
        _claimDurationMs = Meter.CreateHistogram<double>(
            "acta.claims.duration",
            "ms",
            "Time one claim call took, tagged by from: head or watermark."
        );
        _steps = Meter.CreateCounter<long>("acta.steps", "{step}", "Durable step outcomes, tagged by outcome.");
        _lockReleaseFailures = Meter.CreateCounter<long>(
            "acta.lock.release.failures",
            "{failure}",
            "Best-effort lock releases that failed and were left for TTL cleanup."
        );
        _alertProjectionSkips = Meter.CreateCounter<long>(
            "acta.alerts.projection.skips",
            "{skip}",
            "Poison alert events durably skipped by the automatic projector."
        );
        _wakeupPublishes = Meter.CreateCounter<long>(
            "acta.wakeup.publish.attempts",
            "{publish}",
            "Wake publishes, tagged by channel and reason."
        );
        _wakeupPublishFailures = Meter.CreateCounter<long>(
            "acta.wakeup.publish.failures",
            "{publish}",
            "Wake publishes the transport failed to deliver."
        );
        _wakeupWaits = Meter.CreateCounter<long>("acta.wakeup.waits", "{wait}", "Idle claim-loop waits, tagged by how they returned.");
        _unsettledCompletions = Meter.CreateUpDownCounter<long>(
            "acta.completions.unsettled",
            "{completion}",
            "Completion writes still repeating after a failure."
        );
        _completionBatches = Meter.CreateHistogram<int>(
            "acta.completions.batch",
            "{completion}",
            "Completions the finalizer wrote in one call."
        );
        _recoveryPasses = Meter.CreateCounter<long>(
            "acta.recovery.passes",
            "{pass}",
            "Recovery passes this process ran, tagged by outcome: completed or failed."
        );
        _fencedAttempts = Meter.CreateCounter<long>(
            "acta.executions.fenced",
            "{execution}",
            "Attempts stopped without a completion because a write found their job held by another execution."
        );
        _leaseHeadroomMs = Meter.CreateHistogram<double>(
            "acta.lease.headroom",
            "ms",
            "Time an attempt had left before its lease runway ran out when a renewal confirmed its lease."
        );
        _alertLagSeconds = Meter.CreateHistogram<double>(
            "acta.alerts.lag",
            "s",
            "How far the alert projector's cursor stood behind the database clock when a pass began."
        );
        _scheduleDecisions = Meter.CreateCounter<long>(
            "acta.schedule.decisions",
            "{decision}",
            "Scheduling decisions an admission pass applied, tagged by decision: admitted, skipped, expired, blocked, exhausted, or error."
        );
        _scheduleLagMs = Meter.CreateHistogram<double>(
            "acta.schedule.lag",
            "ms",
            "How far past its nominal instant an occurrence stood when its firing was admitted."
        );
        _scheduleDueAgeSeconds = Meter.CreateHistogram<double>(
            "acta.schedule.due.age",
            "s",
            "How long past its evaluation instant each due schedule stood when a pass read it: the overdue frontier."
        );
        _schedulePassMs = Meter.CreateHistogram<double>(
            "acta.schedule.pass",
            "ms",
            "Wall time of one admission pass, its reads, planning, apply, and replans included."
        );
        _scheduleStaleGroups = Meter.CreateCounter<long>(
            "acta.schedule.stale",
            "{group}",
            "Plan groups another writer moved before they applied; each replans on the next try."
        );
        _firingStartDelayMs = Meter.CreateHistogram<double>(
            "acta.firing.start.delay",
            "ms",
            "Time from a firing's admission to the first attempt that ran it, by the worker's clock."
        );
        Meter.CreateObservableGauge(
            "acta.jobs.inflight",
            ObserveInFlight,
            "{job}",
            "Jobs this process holds per namespace, tagged by state: claimed, executing, or finalizing."
        );
    }

    public void RecordExecution(string @namespace, string jobName, string outcome, string? reason, double durationMs)
    {
        var durationEnabled = _executionDurationMs.Enabled;
        var executionsEnabled = _executions.Enabled;
        if (!durationEnabled && !executionsEnabled)
        {
            return;
        }

        var tags = new TagList
        {
            { "namespace", @namespace },
            { "job_name", jobName },
            { "outcome", outcome },
        };

        // Duration excludes reason (a histogram bucket per reason multiplies series for no
        // operator value); the executions counter carries it so failures are sliceable by cause.
        if (durationEnabled)
        {
            Record(_executionDurationMs, durationMs, tags);
        }

        if (!executionsEnabled)
        {
            return;
        }

        if (reason is not null)
        {
            tags.Add("reason", reason);
        }

        Add(_executions, 1, tags);
    }

    public void RecordClaim(string @namespace, string result, int count = 1)
    {
        if (_claims.Enabled)
        {
            Add(_claims, count, new TagList { { "namespace", @namespace }, { "result", result } });
        }
    }

    /// <summary>
    /// The whole call, a wait for a pooled connection included. A claim from the head passes the index entries earlier
    /// claims left, until vacuum takes them, and one from the watermark starts past them, so the two are read apart.
    /// </summary>
    public void RecordClaimDuration(string @namespace, bool fromWatermark, TimeSpan elapsed)
    {
        if (_claimDurationMs.Enabled)
        {
            Record(
                _claimDurationMs,
                elapsed.TotalMilliseconds,
                new TagList { { "namespace", @namespace }, { "from", fromWatermark ? "watermark" : "head" } }
            );
        }
    }

    /// <summary>
    /// namespace is the channel's namespace ("*" for all-worker-namespaces, ABSENT for
    /// job-completion channels whose per-job value would explode cardinality); channel is one of
    /// { worker_namespace, all_worker_namespaces, job_completion }; reason is one of
    /// { work_available, horizon_changed, job_finished, unknown }.
    /// </summary>
    public void RecordWakeupPublish(string? @namespace, string channel, string reason)
    {
        if (!_wakeupPublishes.Enabled)
        {
            return;
        }

        var tags = new TagList { { "channel", channel }, { "reason", reason } };
        if (@namespace is not null)
        {
            tags.Add("namespace", @namespace);
        }

        Add(_wakeupPublishes, 1, tags);
    }

    public void RecordWakeupPublishFailure(string? @namespace, string channel, string reason, string exceptionType)
    {
        if (!_wakeupPublishFailures.Enabled)
        {
            return;
        }

        var tags = new TagList
        {
            { "channel", channel },
            { "reason", reason },
            { "exception_type", exceptionType },
        };
        if (@namespace is not null)
        {
            tags.Add("namespace", @namespace);
        }

        Add(_wakeupPublishFailures, 1, tags);
    }

    /// <summary>
    /// result is one of { signaled, timed-out }; a signaled wait is a wakeup interrupting an idle
    /// sleep.
    /// </summary>
    public void RecordWakeupWait(string @namespace, string result)
    {
        if (_wakeupWaits.Enabled)
        {
            Add(_wakeupWaits, 1, new TagList { { "namespace", @namespace }, { "result", result } });
        }
    }

    /// <summary>
    /// outcome is one of { reused, interrupted, succeeded, failed } - the ones RuntimeJobContext
    /// actually emits, pinned as a set in ActaMetricsTests.
    /// step_name is deliberately excluded: user-defined, would blow up cardinality; it stays on the log scope.
    /// </summary>
    public void RecordStep(string @namespace, string jobName, string outcome)
    {
        if (_steps.Enabled)
        {
            Add(
                _steps,
                1,
                new TagList
                {
                    { "namespace", @namespace },
                    { "job_name", jobName },
                    { "outcome", outcome },
                }
            );
        }
    }

    public void RecordLockReleaseFailure(string @namespace, string jobName, string lockKind, string exceptionType)
    {
        if (_lockReleaseFailures.Enabled)
        {
            Add(
                _lockReleaseFailures,
                1,
                new TagList
                {
                    { "namespace", @namespace },
                    { "job_name", jobName },
                    { "lock_kind", lockKind },
                    { "exception_type", exceptionType },
                }
            );
        }
    }

    /// <summary>
    /// Moves the live count of completion writes that have failed and are still being repeated.
    /// Untagged: the reading is the size of a provider outage this worker is riding out, and every
    /// tag that would slice it (namespace, job name) is already on the log lines the retry emits. It takes no
    /// <c>ledger</c> tag either: a write's +1 and its -1 must land on one series, and the name can arrive between them.
    /// </summary>
    public void RecordUnsettledCompletion(int delta)
    {
        if (_unsettledCompletions.Enabled)
        {
            Add(_unsettledCompletions, delta, default);
        }
    }

    /// <summary>How many completions each finalizer call carried: the batching an operator's load actually gets.</summary>
    public void RecordCompletionBatch(string @namespace, int count)
    {
        if (_completionBatches.Enabled)
        {
            Record(_completionBatches, count, Namespace(@namespace));
        }
    }

    /// <summary>outcome is one of { completed, failed }; a failed pass waits out the interval its heartbeat moved.</summary>
    public void RecordRecoveryPass(string @namespace, string outcome)
    {
        if (_recoveryPasses.Enabled)
        {
            Add(_recoveryPasses, 1, new TagList { { "namespace", @namespace }, { "outcome", outcome } });
        }
    }

    public void RecordAlertProjectionSkip(string @namespace, string reason)
    {
        if (_alertProjectionSkips.Enabled)
        {
            Add(_alertProjectionSkips, 1, new TagList { { "namespace", @namespace }, { "reason", reason } });
        }
    }

    public void RecordFencedAttempt(string @namespace, string jobName)
    {
        if (_fencedAttempts.Enabled)
        {
            Add(_fencedAttempts, 1, new TagList { { "namespace", @namespace }, { "job_name", jobName } });
        }
    }

    /// <summary>A reading near zero is an attempt its worker almost stopped for want of a renewal.</summary>
    public void RecordLeaseHeadroom(string @namespace, TimeSpan headroom)
    {
        if (_leaseHeadroomMs.Enabled)
        {
            Record(_leaseHeadroomMs, headroom.TotalMilliseconds, Namespace(@namespace));
        }
    }

    /// <summary>The wait an alert-required event had before a pass could project it, the safe horizon included.</summary>
    public void RecordAlertLag(string @namespace, TimeSpan lag)
    {
        if (_alertLagSeconds.Enabled)
        {
            Record(_alertLagSeconds, lag.TotalSeconds, Namespace(@namespace));
        }
    }

    /// <summary>
    /// decision is one of { admitted, skipped, expired, blocked, exhausted, error }, pinned in ActaMetricsTests; one
    /// evaluation may take several (a skipped range before an admitted occurrence), each counted.
    /// </summary>
    public void RecordScheduleDecision(string @namespace, string decision)
    {
        if (_scheduleDecisions.Enabled)
        {
            Add(_scheduleDecisions, 1, new TagList { { "namespace", @namespace }, { "decision", decision } });
        }
    }

    /// <summary>A reading inside the grace is an admitter that arrived in time; past it, a range the misfire policy decided.</summary>
    public void RecordScheduleLag(string @namespace, TimeSpan lag)
    {
        if (_scheduleLagMs.Enabled)
        {
            Record(_scheduleLagMs, Math.Max(0, lag.TotalMilliseconds), Namespace(@namespace));
        }
    }

    /// <summary>Recorded once per due schedule per pass; the maximum is the age of the namespace's overdue frontier.</summary>
    public void RecordScheduleDueAge(string @namespace, TimeSpan age)
    {
        if (_scheduleDueAgeSeconds.Enabled)
        {
            Record(_scheduleDueAgeSeconds, Math.Max(0, age.TotalSeconds), Namespace(@namespace));
        }
    }

    /// <summary>One pass's wall time, and the plan groups it had to replan because another host moved them first.</summary>
    public void RecordSchedulePass(string @namespace, TimeSpan elapsed, int staleGroups)
    {
        var passEnabled = _schedulePassMs.Enabled;
        var staleEnabled = staleGroups > 0 && _scheduleStaleGroups.Enabled;
        if (!passEnabled && !staleEnabled)
        {
            return;
        }

        var tags = Namespace(@namespace);
        if (passEnabled)
        {
            Record(_schedulePassMs, elapsed.TotalMilliseconds, tags);
        }
        if (staleEnabled)
        {
            Add(_scheduleStaleGroups, staleGroups, tags);
        }
    }

    /// <summary>The admission instant is the database clock and the start the worker's, so the reading carries their skew; a negative one reads as zero.</summary>
    public void RecordFiringStartDelay(string @namespace, string jobName, TimeSpan delay)
    {
        if (_firingStartDelayMs.Enabled)
        {
            Record(
                _firingStartDelayMs,
                Math.Max(0, delay.TotalMilliseconds),
                new TagList { { "namespace", @namespace }, { "job_name", jobName } }
            );
        }
    }

    public void AddInFlightSource(string @namespace, Func<InFlightJobState, int> liveCount)
    {
        lock (_inFlightSources)
        {
            _inFlightSources.Add((@namespace, liveCount));
        }
    }

    private IEnumerable<Measurement<int>> ObserveInFlight()
    {
        lock (_inFlightSources)
        {
            return
            [
                .. _inFlightSources.SelectMany(source =>
                    InFlightStates.Select(state => new Measurement<int>(
                        source.LiveCount(state.State),
                        WithLedger(new TagList { { "namespace", source.Namespace }, { "state", state.Tag } })
                    ))
                ),
            ];
        }
    }

    public void Dispose() => Meter.Dispose();

    private static TagList Namespace(string @namespace) => new() { { "namespace", @namespace } };

    /// <summary>
    /// The tags with <c>ledger</c> added, the name of the ledger this process loaded, when that ledger has one. Read
    /// for each measurement, since a deploy names a ledger while its hosts run.
    /// </summary>
    private TagList WithLedger(TagList tags)
    {
        if (_ledgers?.Current?.Ledger?.LedgerName is { } name)
        {
            tags.Add("ledger", name);
        }

        return tags;
    }

    /// <summary>
    /// Every instrument write goes through here or a sibling below, so a listener that throws costs its measurement and
    /// never its caller: a claim loop, an admitter pass, or a settlement carries on.
    /// </summary>
    private void Add<T>(Counter<T> counter, T delta, TagList tags)
        where T : struct
    {
        try
        {
            counter.Add(delta, WithLedger(tags));
        }
        catch (Exception)
        {
            // A listener that threw: the measurement is lost, the caller carries on.
        }
    }

    private static void Add<T>(UpDownCounter<T> counter, T delta, in TagList tags)
        where T : struct
    {
        try
        {
            counter.Add(delta, in tags);
        }
        catch (Exception)
        {
            // A listener that threw: the measurement is lost, the caller carries on.
        }
    }

    private void Record<T>(Histogram<T> histogram, T value, TagList tags)
        where T : struct
    {
        try
        {
            histogram.Record(value, WithLedger(tags));
        }
        catch (Exception)
        {
            // A listener that threw: the measurement is lost, the caller carries on.
        }
    }
}
