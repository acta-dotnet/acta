namespace Acta;

/// <summary>
/// <see cref="ISchedules.TriggerAsync"/>: a manual firing, an envelope with no contributors. On a Permanent
/// definition it fires the slot when the slot is Idle; a busy, held, cancelled, or finished slot is Rejected. On a
/// PerOccurrence definition it admits a manual root through the admission statement, charged to the schedule; a full
/// schedule is Rejected. A paused schedule, or one in a suspended namespace, is Rejected either way, and no schedule
/// cursor moves.
/// </summary>
internal sealed class TriggerScheduleHandler(
    GetScheduleTargetHandler getScheduleTarget,
    AdmitScheduleFiringsHandler admitScheduleFirings,
    IDbSession session,
    WorkerWakeupPublisher wakeup
)
{
    private static readonly TriggerScheduleResponse NotFound = new(ControlAction.NotFound, null, null, null, null, null);

    /// <summary>Reads of a per-occurrence schedule whose state another writer moved between the read and the apply.</summary>
    private const int MaxReplans = 2;

    public async Task<TriggerScheduleResponse> HandleAsync(TriggerScheduleCommand command, CancellationToken ct)
    {
        if (StepContext.Transactional is { } step)
        {
            throw step.Refuse("A manual trigger can start a job apart from the step. Trigger the schedule outside the step.");
        }
        for (var replan = 0; ; replan++)
        {
            if (await getScheduleTarget.HandleAsync(new GetScheduleTargetQuery(command.Schedule), ct) is not { } target)
            {
                return NotFound;
            }

            if (target.NamespaceStatus != NamespaceStatus.Active)
            {
                return Answer(ControlAction.Rejected, target);
            }

            if (target.JobId is { } slotId)
            {
                return await FireSlotAsync(command, target, slotId, ct);
            }

            if (
                target.Status == ScheduleStatus.Paused
                || target.OutstandingCount >= target.MaxOutstanding
                || (target.TenantStatus is { } tenantStatus && tenantStatus != TenantStatus.Active)
            )
            {
                return Answer(ControlAction.Rejected, target);
            }

            if (await AdmitRootAsync(command, target, ct) is { } root)
            {
                await wakeup.WakeAsync(WorkerWakeupChannel.AllWorkerNamespaces, WorkerWakeupReason.WorkAvailable, ct);
                return Answer(ControlAction.Applied, target, root);
            }

            if (replan == MaxReplans)
            {
                return Answer(ControlAction.Rejected, target);
            }
        }
    }

    /// <summary>
    /// A manual root: one admitting group, keyed by its firing so it is never deduplicated, and its schedule as a
    /// check-only row, so a pause or a lowered capacity committed after the read rejects it. Answers the root's ref when
    /// the group applied.
    /// </summary>
    private async Task<JobRef?> AdmitRootAsync(TriggerScheduleCommand command, GetScheduleTargetResponse target, CancellationToken ct)
    {
        var firingId = Guid.CreateVersion7();
        var root = JobRef.New();
        var group = new AdmitScheduleFiringsGroup(
            Ordinal: 0,
            JobId: null,
            ExpectedJobVersion: null,
            ScheduleId: target.ScheduleId,
            ExpectedStateVersion: target.StateVersion,
            Admit: true,
            Envelope: new FiringEnvelope(firingId, FiringEnvelope.ManualKind, target.NowUtc, []).ToJson(),
            JobRef: root.Value,
            IdempotencyKey: ManualKey(firingId),
            TriggerMessage: command.ReasonMessage.Truncate(ActaTextLimits.EventMessage),
            TriggerActor: JobControlActor.Operator(command.Actor),
            TriggerDetails: ScheduleControl.DetailsText(target.ScheduleName)
        );
        var read = AdmitScheduleFiringsValues.Check(0, target.ScheduleId, target.ScheduleName, target.StateVersion, target.Version);
        var outcome = await admitScheduleFirings.HandleAsync(new AdmitScheduleFiringsCommand(target.NamespaceId, [group], [read]), ct);
        return outcome.Groups[0].Applied ? new JobRef(root.Value, session.LedgerName) : null;
    }

    /// <summary>The key a manual root is inserted under: its firing's id as 32 lowercase hex, so no two firings share one.</summary>
    internal static string ManualKey(Guid firingId) => "sys.manual." + firingId.ToString("N");

    private async Task<TriggerScheduleResponse> FireSlotAsync(
        TriggerScheduleCommand command,
        GetScheduleTargetResponse target,
        long slotId,
        CancellationToken ct
    )
    {
        var name = target.ScheduleName;
        var envelope = new FiringEnvelope(Guid.CreateVersion7(), FiringEnvelope.ManualKind, target.NowUtc, []).ToJson();
        var response = await session.ExecuteOneAsync(
            new StoreCommand("TriggerSchedule"),
            cmd =>
            {
                cmd.Add(session.Dialect, ActaSchema.Schedule.JobId, slotId);
                cmd.Add(session.Dialect, ActaSchema.Schedule.ScheduleId, target.ScheduleId);
                cmd.Add(session.Dialect, ActaSchema.Sql.FiringEnvelope, envelope);
                cmd.AddEventFields(
                    session.Dialect,
                    command.ReasonMessage.Truncate(ActaTextLimits.EventMessage),
                    JobControlActor.Operator(command.Actor),
                    ScheduleControl.Details(name)
                );
            },
            DbProjectionResolver.Resolve<TriggerScheduleResponse>(session.LedgerName),
            ct
        );
        await JobControl.WakeWorkersIfAsync(wakeup, response.Action == ControlAction.Applied, ct);
        return response;
    }

    private static TriggerScheduleResponse Answer(ControlAction action, GetScheduleTargetResponse target, JobRef? jobRef = null) =>
        new(action, target.Status, target.PausedUntilUtc, target.NextOccurrenceAtUtc, target.Version, jobRef);
}
