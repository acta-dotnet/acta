using System.Text.Json;
using Microsoft.Extensions.Options;

namespace Acta;

/// <summary>
/// <c>sys.outbox</c>, the external-outbox relay: a recurring, competitively claimed <c>[Job]</c> added to a namespace only by
/// <c>AddOutboxRelay</c>. Each tick applies parked operator commands (<see cref="OutboxSignalApplier"/>) first, so rows a
/// requeue frees are claimable in the same pass, drains a bounded slice of due source rows through <see cref="OutboxRelay"/>,
/// keeps the quarantine alert, and writes its accounting to the slot's <see cref="OutboxTickSummary.VariableName"/> variable
/// for operator surfaces on any peer. <c>EventRecording = Failures</c> keeps successful ticks out of <c>events</c>, and an
/// infrastructure failure fails the tick, which alerts at <c>Critical</c>; staging sends no wakeup, so the cadence is the pickup floor.
/// </summary>
internal sealed class OutboxJob(
    OutboxRelayRegistry registry,
    OutboxOperations outbox,
    AlertsOperations alerts,
    DefinitionsOperations definitions,
    IOptions<JobsOptions> options
)
{
    internal const string QuarantineAlertKey = "sys.outbox.quarantine";

    [Job(
        "sys.outbox",
        Priority = JobPriority.Realtime,
        EventRecording = EventRecording.Failures,
        AlertProfile = AlertProfile.Critical,
        ScheduledDelivery = ScheduledDelivery.Permanent,
        Backoff = SystemJobs.Backoff
    )]
    [Schedule("default", "*/5 * * * * *")]
    public async Task Handle(JobContext ctx, CancellationToken ct)
    {
        // The relay is the executing namespace's own: resolve THIS namespace's registration and a source
        // store + service bound to it, so a multi-Run host drains each namespace's source independently.
        var registration = registry.Registration(ctx.JobNamespace);
        var service = registry.Service(ctx.JobNamespace);

        var (requeued, discarded) = await new OutboxSignalApplier(service.Source, outbox).ApplyAsync(ctx.JobId, ct);

        var (summary, quarantined) = await service.RunTickAsync(
            new OutboxRelayTickOptions(
                registration.SourceName,
                registration.QuarantineThreshold,
                options.Value.Advanced.LeaseTtlSeconds,
                options.Value.Advanced.MaxInlinePayloadBytes
            ),
            ct
        );

        // The namespace's one quarantine incident is open exactly while its source holds quarantined rows: a pass that
        // quarantines more collapses onto it, one that finds rows and no open incident opens it again, whatever closed
        // it, and one that finds none resolves it, whatever emptied the quarantine.
        var open = await alerts.GetAlertRefByDeduplicationKeyAsync(ctx.NamespaceId, QuarantineAlertKey, ct);
        if (quarantined.Count > 0 || (summary.QuarantineTotal > 0 && open is null))
        {
            await RaiseQuarantineAlertAsync(ctx, registration.SourceName, summary.QuarantineTotal, quarantined, ct);
        }
        else if (summary.QuarantineTotal == 0 && open is not null)
        {
            await ctx.ResolveAlertConditionAsync(QuarantineAlertKey);
        }

        // A failed tick throws above and leaves the previous status standing. The summary is serialized with Acta's
        // own context rather than the app's payload serializer, so every peer reads it back the same way.
        var status = JsonSerializer.SerializeToUtf8Bytes(
            summary with
            {
                Requeued = requeued,
                Discarded = discarded,
            },
            OutboxTickSummaryJsonContext.Default.OutboxTickSummary
        );
        await ctx.SetVariableAsync(OutboxTickSummary.VariableName, JobPayload.Trusted(JobPayloadFormat.Json, status));
    }

    private async Task RaiseQuarantineAlertAsync(
        JobContext ctx,
        string source,
        long total,
        IReadOnlyList<Guid> quarantined,
        CancellationToken ct
    )
    {
        // The channel in force for the job's own failure alerts, an operator's override included; none routes to default.
        var channel = (await definitions.GetAsync(ctx.JobNamespace, ctx.JobName, ct))?.AlertChannelNameEffective;
        var message =
            quarantined.Count > 0
                ? $"Outbox source '{source}' holds {total} quarantined row(s); this pass quarantined {quarantined.Count}: "
                    + $"[{OutboxRelay.FormatSample(quarantined)}]."
                : $"Outbox source '{source}' holds {total} quarantined row(s).";
        await ctx.AlertConditionAsync(
            $"Outbox source '{source}' quarantined rows",
            message,
            AlertSeverity.Critical,
            channel,
            QuarantineAlertKey
        );
    }
}

/// <summary>
/// Applies a <c>sys.outbox</c> slot's parked operator commands to its source, requeue then discard. Per command: store
/// the Quarantined rows it targets as its plan in its own row, apply it to those rows at the source, then consume it
/// with its evidence event in one ledger statement. A pass that finds the command planned replays the plan, which skips
/// rows already moved (both verbs match Quarantined rows only), and its event counts the planned rows. A pass whose read
/// no longer matches the stored command stops before the source when it would plan, and records nothing when it would
/// consume.
/// </summary>
internal sealed class OutboxSignalApplier(OutboxOperations.Source source, OutboxOperations outbox)
{
    /// <summary>The planned rows one source statement moves, so a plan of any size is applied inside the command timeout.</summary>
    internal const int ApplyBatch = 1000;

    public async Task<(int Requeued, int Discarded)> ApplyAsync(long slotJobId, CancellationToken ct)
    {
        var requeued = await ApplyOneAsync(slotJobId, OutboxSignalNames.Requeue, ct);
        var discarded = await ApplyOneAsync(slotJobId, OutboxSignalNames.Discard, ct);
        return (requeued, discarded);
    }

    private async Task<int> ApplyOneAsync(long slotJobId, string name, CancellationToken ct)
    {
        var row = (await outbox.GetOutboxSignalAsync(slotJobId, name, ct))?.Signal;
        if (row is null)
        {
            return 0;
        }

        OutboxSignalPayload? payload;
        try
        {
            payload = JsonSerializer.Deserialize(row.Value, OutboxSignalJsonContext.Default.OutboxSignalPayload);
        }
        catch (JsonException)
        {
            payload = null;
        }

        if (payload is null)
        {
            // A malformed command must not wedge the two-name inbox: consume it, leave the trail.
            await outbox.ConsumeOutboxSignalAsync(
                new ConsumeOutboxSignalCommand(
                    slotJobId,
                    name,
                    row.Value,
                    EventCodeFor(name),
                    null,
                    "Malformed operator command discarded unapplied."
                ),
                ct
            );
            return 0;
        }

        var value = row.Value;
        var planned = payload.PlannedIds;
        if (planned is null)
        {
            planned = (await source.ListQuarantinedIdsAsync(new ListQuarantinedOutboxIdsQuery(payload.JobRefs), ct)).JobRefs;
            var plannedValue = StoredJson.Write(payload with { PlannedIds = planned }, OutboxSignalJsonContext.Default.OutboxSignalPayload);
            if (!(await outbox.PlanOutboxSignalAsync(slotJobId, name, value, plannedValue, ct)).Planned)
            {
                return 0;
            }

            value = plannedValue;
        }

        var affected = new List<Guid>();
        foreach (var batch in planned.Chunk(ApplyBatch))
        {
            affected.AddRange(
                name == OutboxSignalNames.Requeue
                    ? (await source.RequeueQuarantinedAsync(new RequeueQuarantinedOutboxCommand(batch), ct)).JobRefs
                    : (await source.DiscardQuarantinedAsync(new DiscardQuarantinedOutboxCommand(batch), ct)).JobRefs
            );
        }

        // A pass that found the command planned changes only what an earlier pass left undone, so its evidence is
        // the plan.
        var evidence = payload.PlannedIds is null ? affected : planned;
        var consumed = await outbox.ConsumeOutboxSignalAsync(
            new ConsumeOutboxSignalCommand(
                slotJobId,
                name,
                value,
                EventCodeFor(name),
                payload.Actor,
                Evidence(payload.ReasonMessage, evidence)
            ),
            ct
        );
        return consumed.Consumed ? evidence.Count : 0;
    }

    private static EventCode EventCodeFor(string name) =>
        name == OutboxSignalNames.Requeue ? EventCode.OutboxRequeued : EventCode.OutboxDiscarded;

    /// <summary>
    /// The evidence line: operator justification first, then the applied count and the bounded id
    /// sample, truncated to the events column width.
    /// </summary>
    private static string Evidence(string? reasonMessage, IReadOnlyList<Guid> affected)
    {
        var applied = $"{affected.Count} row(s): [{OutboxRelay.FormatSample(affected)}]";
        var text = string.IsNullOrEmpty(reasonMessage) ? applied : $"{reasonMessage} - {applied}";
        return text.Truncate(ActaTextLimits.EventMessage)!;
    }
}
