using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Acta;

/// <summary>
/// Recurring <c>sys.alerts</c> projector and delivery job, competitively claimed once per namespace. Generate classifies
/// alertable events from their immutable code and reason, applies the definition profile, and collapses automatic
/// alerts onto one open incident row per job and condition, draining in bounded batches and checkpointing its cursor
/// after each; a deterministic poison event is recorded before the cursor advances and replayed at the start of each
/// pass, a transient failure keeps it for retry. <see cref="AlertDelivery"/> resolves channels and transports and settles each row against its version at
/// selection, at least once (a crash after send may resend). An alert resolved before selection is not sent, and resolution stops further attempts.
/// </summary>
internal sealed class AlertsJob(
    AlertsOperations alerts,
    IActaClock clock,
    AlertChannelRegistry channels,
    IAlertTransportRegistry transports,
    IOptions<JobsOptions> options,
    ILogger<AlertsJob>? log = null,
    ActaMetrics? metrics = null
)
{
    /// <summary>
    /// User-kebab: stored on the sys.alerts slot's own variable bag, so no user variable collides.
    /// Internal because the crash-replay and poison-event tests stage their failures against this
    /// exact checkpoint name; referencing the constant makes a rename a compile error instead of a
    /// spec that quietly stops staging its crash.
    /// </summary>
    internal const string CursorVariableName = AlertsCursor.VariableName;

    /// <summary>
    /// Internal so skip-record specs stage the same variable names as the projector.
    /// </summary>
    internal const string SkipVariablePrefix = PoisonAlertEvent.VariablePrefix;
    private const string DefaultChannelName = "default";
    private const int GenerateBatchSize = 256;

    /// <summary>
    /// The generate drain's two bounds. 40 batches of 256 is 10,240 events in one invocation: a burst clears in a tick
    /// instead of the ~40 minutes one batch per minute took, while the pass still has a ceiling. The 30s budget is
    /// soft and checked between batches, so the batch in flight always finishes and checkpoints; it makes a long pass
    /// yield well inside the 300s execution timeout sys.alerts inherits as the backstop. Delivery is not drained this
    /// way and stays at DeliverBatchSize per invocation: 10,000 webhooks in one tick would turn protecting the
    /// database into an outage on the operator's own channel.
    /// </summary>
    private const int GenerateMaxBatches = 40;
    private static readonly TimeSpan GenerateTimeBudget = TimeSpan.FromSeconds(30);

    private readonly AlertsOperations _alerts = alerts;
    private readonly IActaClock _clock = clock;
    private readonly int _failureThreshold = options.Value.AlertFailureThreshold;
    private readonly ILogger _log = log ?? NullLogger<AlertsJob>.Instance;
    private readonly ActaMetrics? _metrics = metrics;
    private readonly AlertDelivery _delivery = new(
        alerts,
        channels,
        transports,
        options.Value.AlertDeliveryMaxRetries,
        options.Value.AlertReminderInterval,
        log ?? NullLogger<AlertsJob>.Instance
    );

    /// <summary>
    /// The shipped drain bounds as one value. Internal because the drain specs stage backlogs
    /// relative to the real batch size rather than to a literal 256, so raising the constant keeps
    /// those specs spanning batches instead of quietly collapsing into single-batch passes.
    /// </summary>
    internal static readonly AlertDrainBudget DefaultDrain = new(GenerateBatchSize, GenerateMaxBatches, GenerateTimeBudget);

    /// <summary>
    /// The bounds the generate drain runs under, defaulting to <see cref="DefaultDrain"/>. Init-only
    /// and internal so the drain specs can reach the batch cap and spend the time budget without
    /// staging ten thousand events or timing a wall clock; production never assigns it.
    /// </summary>
    internal AlertDrainBudget Drain { get; init; } = DefaultDrain;

    /// <summary>What a delivery pass may spend: ten seconds on one send, and the generate drain's budget on all of them.</summary>
    internal static readonly AlertDeliveryBudget DefaultDelivery = new(TimeSpan.FromSeconds(10), GenerateTimeBudget);

    /// <summary>Init-only and internal as <see cref="Drain"/> is: a spec reaches a bound without waiting out a wall clock.</summary>
    internal AlertDeliveryBudget Delivery { get; init; } = DefaultDelivery;

    /// <summary>
    /// Runs one alerting pass for the firing namespace: projects new alert-relevant events into
    /// <c>alerts</c> rows, then delivers the rows that are due. <c>EventRecording = Failures</c> keeps idle
    /// ticks out of <c>events</c>.
    /// </summary>
    [Job(
        "sys.alerts",
        Priority = JobPriorityCode.Realtime,
        EventRecording = EventRecordingCode.Failures,
        AlertProfile = AlertProfileCode.SysCritical,
        Backoff = SystemJobs.Backoff
    )]
    [Schedule("default", Cron.EveryMinute)]
    public async Task Handle(JobContext ctx, CancellationToken ct)
    {
        // The database clock is read once, here, and every settlement below stamps itself from that
        // instant plus the time the pass has spent since - see AlertSettlementClock for why a pass-start
        // instant alone is the wrong base once a pass can legally run for tens of seconds.
        // Anchored BEFORE the clock query: the database stamps its instant while the request is in
        // flight, so measuring from after the response drops the round trip and stamps every
        // settlement - and the reminder and retry instants derived from it - early by that much.
        var clockRequestedAt = Stopwatch.GetTimestamp();
        var nowUtc = await _clock.GetUtcNowAsync(ct);
        var settlement = new AlertSettlementClock(nowUtc, clockRequestedAt);
        var cursor = await GenerateAsync(ctx, nowUtc, ct);
        await _delivery.DeliverAsync(ctx, cursor, settlement, Delivery, ct);
    }

    /// <summary>
    /// The horizon of a pass whose database clock read <paramref name="nowUtc"/>: the safe-horizon lag behind
    /// it, floored to the millisecond, the coarsest precision a provider keeps a stamp at, so the instant
    /// a short batch checkpoints is one a stored stamp can equal exactly rather than fall a rounding short of.
    /// </summary>
    internal static DateTime SafeHorizon(DateTime nowUtc, TimeSpan lag)
    {
        var ticks = (nowUtc - lag).Ticks;
        return new DateTime(ticks - (ticks % TimeSpan.TicksPerMillisecond), DateTimeKind.Utc);
    }

    /// <summary>
    /// Whether a profile raises alerts on its own. <c>None</c> raises nothing, and neither does a profile a newer
    /// Acta wrote, which this build reads as <c>Unspecified</c> and cannot act on.
    /// </summary>
    internal static bool IsEnabled(AlertProfileCode profile) => profile is not (AlertProfileCode.None or AlertProfileCode.Unspecified);

    /// <summary>
    /// One bounded drain per invocation, until the backlog, the batch cap, or the budget runs out. The cursor is
    /// written after every batch, so whatever ends the pass keeps every batch already projected, and re-offering the
    /// batch in flight is safe because raise and resolve refuse to move an incident an equal-or-newer event marked.
    /// The cursor is the (stamp, id) pair of the last row read, never an id alone, since the two orders can invert;
    /// the read is bounded by the safe horizon, behind which every alertable row has committed, so a short batch
    /// advances the cursor's instant to it and nothing is rescanned; any other event source reopens that.
    /// </summary>
    private async Task<AlertsCursor> GenerateAsync(JobContext ctx, DateTime nowUtc, CancellationToken ct)
    {
        // A monotonic clock bounds work cooperatively across replay and the forward drain.
        var elapsed = Stopwatch.StartNew();

        // Read before the replay, which never moves the cursor, so a replay that keeps failing cannot hide the lag. A
        // namespace's first pass has no cursor yet, so there is no wait to report.
        var cursor = await ctx.GetVariableOrDefaultAsync(CursorVariableName, new AlertsCursor(0L, 0L), ct);
        if (cursor.Ticks > 0)
        {
            _metrics?.RecordAlertLag(ctx.JobNamespace, nowUtc - cursor.Utc);
        }
        await ReplaySkippedAsync(ctx, elapsed, ct);

        var horizonUtc = SafeHorizon(nowUtc, _alerts.SafeHorizonLag);
        var cursorUtc = cursor.Utc;
        var cursorId = cursor.EventId;
        var projected = 0;

        for (var batch = 0; batch < Drain.MaxBatches; batch++)
        {
            var events = (
                await _alerts.ListAlertableEventsAsync(ctx.NamespaceId, cursorUtc, cursorId, Drain.BatchSize, horizonUtc, ct)
            ).Events;

            foreach (var e in events)
            {
                try
                {
                    await ProjectAsync(ctx, e, ct);
                }
                catch (AlertProjectionDataException ex) when (ex.Reason == AlertProjectionDataException.UnknownJob)
                {
                    // Its job is gone, so the event has no subject left to alert on and no later pass can project it: it
                    // is passed with no skip record, which would hold the retention floor at it for good.
                    LogSubjectGone(ctx, e.EventId);
                }
                catch (AlertProjectionDataException ex)
                {
                    await RecordProjectionSkipAsync(ctx, e, ex, ct);
                }
            }

            projected += events.Count;
            var nextUtc = cursorUtc;
            var nextId = cursorId;
            if (events.Count > 0)
            {
                nextUtc = events[^1].CreatedAtUtc;
                nextId = events[^1].EventId;
            }

            // A short read is the end of what this pass can have: the query takes everything past the
            // cursor and behind the horizon, up to the limit, so asking again would come back empty, and
            // every row stamped at or before the horizon is committed, so the instant may move up to it.
            // Events newer than the horizon are not a backlog this pass is behind on - they are not
            // eligible yet, and the next pass picks them up once they age past it.
            var shortBatch = events.Count < Drain.BatchSize;
            if (shortBatch && horizonUtc > nextUtc)
            {
                nextUtc = horizonUtc;
            }

            // One write for both halves: a stale writer past its lease can only ever put back a whole
            // older checkpoint, which replays, never a mixed one, which would skip.
            if (nextId != cursorId || nextUtc != cursorUtc)
            {
                cursor = new AlertsCursor(nextUtc.Ticks, nextId);
                await ctx.SetVariableAsync(CursorVariableName, cursor, ct);
                cursorId = nextId;
                cursorUtc = nextUtc;
            }

            if (shortBatch)
            {
                return cursor;
            }

            if (elapsed.Elapsed >= Drain.TimeBudget)
            {
                LogDrainBound(ctx, "time-budget", projected, elapsed);
                return cursor;
            }
        }

        LogDrainBound(ctx, "batch-cap", projected, elapsed);
        return cursor;
    }

    /// <summary>
    /// Information, not Warning: reaching a bound is the design working. The line an operator wants
    /// is the one that explains why a backlog is clearing a tick at a time, so it names which bound
    /// ended the pass and how much the pass got through.
    /// </summary>
    private void LogDrainBound(JobContext ctx, string reason, int projected, Stopwatch elapsed)
    {
        if (_log.IsEnabled(LogLevel.Information))
        {
            var detail = $"{reason} bound, {projected} events projected";
            ActaLog.AlertDrainStoppedAtBound(_log, ctx.JobNamespace, elapsed.ElapsedMilliseconds, detail);
        }
    }

    /// <summary>
    /// Replays the poison events this projector skipped, behind the cursor or not. One a newer success of its job
    /// supersedes is dispositioned without a raise, since the incident it would open has closed, and one the ledger no
    /// longer holds, or whose job is gone, has nothing left to replay; either way its record is deleted, as it is once a
    /// replay projects. One still malformed keeps its record until it projects or its definition disables alerts.
    /// </summary>
    private async Task ReplaySkippedAsync(JobContext ctx, Stopwatch elapsed, CancellationToken ct)
    {
        var floor = await _alerts.GetAlertFloorAsync(ctx.NamespaceId, ct);
        if (floor.PoisonJson() is not { } poisonJson)
        {
            return;
        }

        var events = (await _alerts.ListPoisonAlertEventsAsync(ctx.NamespaceId, poisonJson, ct)).Events;
        var held = events.Select(e => e.EventId).ToHashSet();
        foreach (var gone in floor.Poison.Where(skip => !held.Contains(skip.EventId)))
        {
            await ctx.DeleteVariableAsync(gone.VariableName, ct);
        }

        foreach (var e in events)
        {
            if (elapsed.Elapsed >= Drain.TimeBudget)
            {
                break;
            }

            var gone = false;
            if (!e.Superseded && IsEnabled(e.AlertProfile))
            {
                try
                {
                    await ProjectAsync(ctx, e, ct);
                }
                catch (AlertProjectionDataException ex)
                {
                    gone = ex.Reason == AlertProjectionDataException.UnknownJob;
                    if (!gone)
                    {
                        continue;
                    }
                }
            }

            await ctx.DeleteVariableAsync(new PoisonAlertEvent(e.EventId, e.JobId, e.CreatedAtUtc.Ticks).VariableName, ct);
            if (_log.IsEnabled(LogLevel.Information))
            {
                var disposition =
                    gone ? "job gone"
                    : e.Superseded ? "superseded"
                    : !IsEnabled(e.AlertProfile) ? "disabled"
                    : "projected";
                var detail = $"{e.EventId}, {disposition}";
                ActaLog.AlertEventReplayed(_log, detail, ctx.JobNamespace);
            }
        }
    }

    private void LogSubjectGone(JobContext ctx, long eventId)
    {
        if (_log.IsEnabled(LogLevel.Information))
        {
            var detail = eventId.ToString(CultureInfo.InvariantCulture);
            ActaLog.AlertEventJobGone(_log, detail, ctx.JobNamespace);
        }

        _metrics?.RecordAlertProjectionSkip(ctx.JobNamespace, AlertProjectionDataException.UnknownJob);
    }

    private async Task RecordProjectionSkipAsync(
        JobContext ctx,
        AlertableEvent e,
        AlertProjectionDataException exception,
        CancellationToken ct
    )
    {
        var reason = exception.Reason;
        var skip = new PoisonAlertEvent(e.EventId, e.JobId, e.CreatedAtUtc.Ticks);
        var variableName = skip.VariableName;
        var detail = exception.Message.Truncate(ActaTextLimits.EventMessage)!;
        var durableRecord = skip.Record(ctx.JobNamespace, reason, exception.GetType().Name, detail);

        // Persist before moving the shared cursor. If this write fails, the whole pass fails and the event
        // is retried. A crash after this write but before the cursor update safely overwrites the same variable.
        await ctx.SetVariableAsync(variableName, durableRecord, ct);

        if (_log.IsEnabled(LogLevel.Warning))
        {
            ActaLog.PoisonAlertEventSkipped(
                _log,
                exception,
                $"{e.EventId}, {reason}, durable outcome recorded in job variable '{variableName}'",
                ctx.JobNamespace
            );
        }
        _metrics?.RecordAlertProjectionSkip(ctx.JobNamespace, reason);
    }

    /// <summary>
    /// Classify one event and emit the alerts selected by its definition profile. Failure events
    /// can fire first-failure, final-failure, or threshold-reached alerts, and a final failure closes
    /// the job's older open ones. A success emits nothing: it only closes this job's open automatic
    /// failure alerts, keeping the resolved timestamp as the single source of truth for open state.
    /// </summary>
    private async Task ProjectAsync(JobContext ctx, AlertableEvent e, CancellationToken ct)
    {
        var profile = e.AlertProfile;
        if (!IsEnabled(profile))
        {
            return;
        }

        // SysCritical only raises the severity to Critical; the channel is uniform (the declared
        // one, else the configured "default" log channel), so system-job failures sink to logs out of the box.
        var system = profile == AlertProfileCode.SysCritical;
        var channel = e.AlertChannelName ?? DefaultChannelName;

        if (e.EventCode == EventCode.JobExecutionSucceeded)
        {
            // Resolution is job-instance-scoped: a success closes only THIS job's open automatic failure
            // alerts, never a sibling job of the same definition, and writes no alert of its own. Resolve
            // on EVERY success (no per-pass dedup): within one batch a job can go fail -> success -> fail
            // -> success, where the second failure opened a SECOND incident on the same key; only
            // resolving each success keeps it from lingering unresolved. The op is idempotent and a
            // success with nothing open closes nothing, so the repeat costs a no-op. The success event's
            // own id rides along: the resolve closes only alerts an OLDER event moved, so replaying this
            // success behind a newer failure leaves the alert that failure opened open.
            await _alerts.ResolveAlertsAsync(ctx.NamespaceId, e.JobId, e.EventId, ct);
            return;
        }

        if (e.EventCode == EventCode.JobFailed)
        {
            var severity = system
                ? AlertSeverityCode.Critical
                : (profile == AlertProfileCode.Info ? AlertSeverityCode.Info : AlertSeverityCode.Error);
            await EmitAsync(ctx, e, channel, AlertKindCode.FinalFailure, severity, ct);
            // The job failed for good, so the incidents that say it is still retrying are superseded. The resolve
            // closes only alerts an older event moved, so the final-failure alert this event just raised stays open.
            await _alerts.ResolveAlertsAsync(ctx.NamespaceId, e.JobId, e.EventId, ct);
            return;
        }

        // Non-terminal failure (re-armed for retry, for the next occurrence, or back onto a wait whose
        // timeout it had already resolved when its worker died). Only OnFailure and the system
        // profile alert on these; OnFinalFailure / Info stay quiet until the terminal transition. An attempt
        // the worker itself aborted under lease or lock pressure is an infrastructure retry, not the job
        // failing, and raises nothing until it spends the budget.
        if (
            profile is not (AlertProfileCode.OnFailure or AlertProfileCode.SysCritical)
            || (e.EventCode == EventCode.JobExecutionFailed && e.Reason() == EventReason.AttemptAborted)
        )
        {
            return;
        }

        var firstSeverity = system ? AlertSeverityCode.Critical : AlertSeverityCode.Warning;
        var raise = await EmitAsync(ctx, e, channel, AlertKindCode.FirstFailure, firstSeverity, ct);
        // Escalate only when THIS event is the one the row just absorbed. An applied raise stamps the
        // incoming id as the row's mark, so on a first pass the extra condition changes nothing. A
        // replay-held raise returns the STORED count - already at the threshold - with a newer mark;
        // without the mark check every replayed event under that count re-fired ThresholdReached,
        // blaming the wrong events and inflating the row. The true crossing event still matches the
        // mark on replay, and the ThresholdReached row's own high-water guard makes that re-emit a
        // no-op when the pre-crash emit landed - or a correct single-source recovery when it did not.
        if (raise.OccurrenceCount == _failureThreshold && raise.LastProjectedEventId == e.EventId)
        {
            await EmitAsync(
                ctx,
                e,
                channel,
                AlertKindCode.ThresholdReached,
                system ? AlertSeverityCode.Critical : AlertSeverityCode.Error,
                ct
            );
        }
    }

    private async Task<RaiseAlertResponse> EmitAsync(
        JobContext ctx,
        AlertableEvent e,
        string channel,
        AlertKindCode reason,
        AlertSeverityCode severity,
        CancellationToken ct
    )
    {
        // Retention removed the job and kept its event: there is no ref to key the incident on, and no job to raise it on.
        var jobRef = e.JobRef
            ?? throw new AlertProjectionDataException(AlertProjectionDataException.UnknownJob, "The event's job is gone.", null);
        var deduplicationKey = AutomaticKey(jobRef, reason, e.Reason());

        var (title, message) = Render(e, reason);

        // The two proven poison shapes are re-tagged here, at the site that proves them, so the
        // projector's skip path never swallows an ArgumentException raised by an unrelated defect.
        RaiseAlertCommand command;
        try
        {
            command = RaiseAlertCommand.Create(
                ctx.JobNamespace,
                e.JobId,
                severity,
                reason,
                title,
                message,
                channel,
                AlertDeliveryStatusCode.Pending,
                deduplicationKey,
                // The projecting event's id: the raise increments and re-stamps only when it is newer
                // than the row's mark, and refuses to open an incident behind a mark this identity
                // already carries, so re-projecting a batch after a crash changes nothing.
                e.EventId
            );
        }
        catch (ArgumentException ex)
        {
            // A stored field (channel name, deduplication key) failed canonicalization: the event
            // itself is malformed, and retrying can never fix it.
            throw new AlertProjectionDataException(AlertProjectionDataException.InvalidEvent, ex.Message, ex);
        }

        try
        {
            return await _alerts.RaiseAlertAsync(command, ct);
        }
        catch (ArgumentException ex) when (string.Equals(ex.ParamName, "jobId", StringComparison.Ordinal))
        {
            // The provider's ACTA:ALERT_UNKNOWN_JOB signal: the subject job row is gone (purged
            // between the event write and this projection), so the event can never project.
            throw new AlertProjectionDataException(AlertProjectionDataException.UnknownJob, ex.Message, ex);
        }
    }

    /// <summary>
    /// Encodes the render-don't-pass-typed rule for log sites: a serializing sink must never see
    /// the raw uuid.
    /// </summary>
    internal static string RenderRef(Guid alertRef) => new AlertRef(alertRef).ToString();

    /// <summary>
    /// An automatic incident's identity: the job's ref, so each job of a definition opens its own row and a success
    /// resolves only its own, then the kind and the event's reason, so repeated failures of one job collapse onto one row.
    /// </summary>
    internal static string AutomaticKey(Guid jobRef, AlertKindCode kind, string? reason) =>
        $"auto:{new JobRef(jobRef)}:{kind.Code}:{reason ?? "none"}";

    internal static (string Title, string Message) Render(AlertableEvent e, AlertKindCode reason)
    {
        var reasonText = (e.EventMessage ?? e.Reason() ?? "no reason recorded").TrimEnd();
        // A failure message that already ends its sentence, as an exception message often does, keeps its own stop.
        var reasonSentence = reasonText is [.., '.' or '!' or '?'] ? reasonText : reasonText + ".";
        return reason switch
        {
            AlertKindCode.FinalFailure => ($"Job '{e.JobName}' failed", $"Terminal failure: {reasonSentence}"),
            AlertKindCode.FirstFailure => ($"Job '{e.JobName}' attempt failed", $"Attempt failed: {reasonSentence} Retrying."),
            AlertKindCode.ThresholdReached => (
                $"Job '{e.JobName}' failing repeatedly",
                $"Repeated failures since this incident opened: {reasonSentence}"
            ),
            _ => ($"Job '{e.JobName}'", reasonText),
        };
    }
}

/// <summary>
/// The bounds one <c>sys.alerts</c> generate pass drains within: how many events one batch reads
/// (<c>BatchSize</c>), how many batches the pass may complete (<c>MaxBatches</c>), and the elapsed
/// budget it spends (<c>TimeBudget</c>). The time budget is cooperative: replay checks between skips and the forward
/// drain between batches, so a batch in flight finishes and checkpoints its cursor. The first bound ends the drain.
/// </summary>
internal sealed record AlertDrainBudget(int BatchSize, int MaxBatches, TimeSpan TimeBudget);

/// <summary>The limit on one send and the budget of a whole delivery pass.</summary>
internal sealed record AlertDeliveryBudget(TimeSpan Send, TimeSpan Pass);

/// <summary>
/// The alert projector's classification of an event it passes without projecting: its subject job no longer exists,
/// which nothing can change, so it leaves no record, or a stored field fails canonicalization, which is recorded as a
/// skip and replayed. Any other exception fails the <c>sys.alerts</c> pass, so the shared event cursor never advances
/// over an event that hit an unexpected error.
/// </summary>
internal sealed class AlertProjectionDataException(string reason, string message, Exception? inner) : ActaException(message, inner)
{
    internal const string UnknownJob = "unknown-job";
    internal const string InvalidEvent = "invalid-event";

    /// <summary>The classification: <see cref="UnknownJob"/> or <see cref="InvalidEvent"/>, the one a skip record carries.</summary>
    public string Reason { get; } = reason;
}
