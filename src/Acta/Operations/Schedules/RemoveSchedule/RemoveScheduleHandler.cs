namespace Acta;

/// <summary>
/// <see cref="ISchedules.RemoveAsync(ScheduleLookup, string?, CancellationToken)"/>: acquires the namespace exclusive
/// schedule lock and hard-deletes a runtime dynamic schedule and its state row, refusing declared schedules.
/// </summary>
internal sealed class RemoveScheduleHandler(IDbSession session)
{
    public async Task<RemoveScheduleResponse> HandleAsync(RemoveScheduleCommand command, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(command.Schedule);
        var jobNamespace = NameSyntax.Canonicalize(
            command.Schedule.JobNamespace,
            nameof(command.Schedule.JobNamespace),
            reserveSystem: true
        );
        var jobName = NameSyntax.Canonicalize(
            command.Schedule.JobName,
            nameof(command.Schedule.JobName),
            NameSyntax.ExtendedMaxLength,
            reserveSystem: true
        );
        var scheduleName = NameSyntax.CanonicalizeDataName(
            command.Schedule.ScheduleName,
            nameof(command.Schedule.ScheduleName),
            NameSyntax.ExtendedMaxLength,
            reserveSystem: true
        );

        var row = await session.ExecuteOneAsync(
            new StoreCommand("RemoveSchedule"),
            cmd =>
            {
                cmd.Add(session.Dialect, ActaSchema.Namespace.NamespaceName, jobNamespace);
                cmd.Add(session.Dialect, ActaSchema.Sql.JobNameFilter, jobName);
                cmd.Add(session.Dialect, ActaSchema.Schedule.ScheduleName, scheduleName);
                ScheduleControl.BindTail(cmd, session.Dialect, scheduleName, command.Actor, command.ReasonMessage);
            },
            DbProjectionResolver.Resolve<RemoveScheduleRow>(),
            ct
        );

        return row.Action == ControlAction.Rejected
            ? new RemoveScheduleResponse(
                ControlAction.Rejected,
                row.Version,
                $"Schedule '{scheduleName}' on '{jobNamespace}/{jobName}' is declared in code and cannot be removed at runtime."
            )
            : new RemoveScheduleResponse(row.Action, row.Version);
    }
}

/// <summary>Outcome row returned by <c>RemoveSchedule</c>.</summary>
[DbProjection(ByName = true)]
internal sealed class RemoveScheduleRow
{
    public readonly ControlAction Action;
    public readonly long? Version;

    public RemoveScheduleRow(ControlAction Action, long? Version)
    {
        this.Action = Action;
        this.Version = Version;
    }
}
