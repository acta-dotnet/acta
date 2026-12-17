namespace Acta;

/// <summary>
/// <see cref="ISchedules.PauseAsync"/>: pauses one schedule, indefinitely or until an instant, and parks its next
/// evaluation at that instant. The slot is not touched: a firing the schedule already admitted runs on, and the other
/// schedules of the slot keep their own cursors. One routine call writes the schedule and its state and records
/// <c>schedule.paused</c> against the slot job, or against the definition when the schedule has no slot.
/// </summary>
internal sealed class PauseScheduleHandler(GetScheduleTargetHandler getScheduleTarget, IDbSession session)
{
    private static readonly PauseScheduleResponse NotFound = new(ControlAction.NotFound, null, null, null, null);
    private static readonly PauseScheduleResponse Rejected = new(ControlAction.Rejected, null, null, null, null);

    public async Task<PauseScheduleResponse> HandleAsync(PauseScheduleCommand command, CancellationToken ct)
    {
        if (await getScheduleTarget.HandleAsync(new GetScheduleTargetQuery(command.Schedule), ct) is not { } target)
        {
            return NotFound;
        }

        // Cut to the millisecond, the finest instant every provider stores, so a repeat of the same end compares equal.
        DateTime? untilUtc = command.UntilUtc is { } asked
            ? new DateTime(asked.Ticks - asked.Ticks % TimeSpan.TicksPerMillisecond, DateTimeKind.Utc)
            : null;
        if (untilUtc <= target.NowUtc)
        {
            return Rejected;
        }

        var name = target.ScheduleName;
        return await session.ExecuteOneAsync(
            new StoreCommand("PauseSchedule"),
            cmd =>
            {
                cmd.Add(session.Dialect, ActaSchema.Schedule.ScheduleId, target.ScheduleId);
                cmd.Add(session.Dialect, ActaSchema.Schedule.PausedUntilUtc, untilUtc);
                cmd.Add(session.Dialect, ActaSchema.Schedule.PauseMessage, ScheduleControl.Reason(command.ReasonMessage));
                ScheduleControl.BindTail(cmd, session.Dialect, name, command.Actor, command.ReasonMessage);
            },
            DbProjectionResolver.Resolve<PauseScheduleResponse>(),
            ct
        );
    }
}
