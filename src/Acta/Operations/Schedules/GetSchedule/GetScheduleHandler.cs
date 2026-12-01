namespace Acta;

/// <summary><see cref="ISchedules.GetAsync"/>: canonicalizes the path, then one point read in any status.</summary>
internal sealed class GetScheduleHandler(IDbSession session)
{
    public Task<GetScheduleResponse?> HandleAsync(GetScheduleQuery query, CancellationToken ct)
    {
        var schedule = query.Schedule;
        ArgumentNullException.ThrowIfNull(schedule);
        var jobNamespace = NameSyntax.Canonicalize(schedule.JobNamespace, nameof(schedule.JobNamespace));
        var jobName = NameSyntax.Canonicalize(schedule.JobName, nameof(schedule.JobName), NameSyntax.ExtendedMaxLength);
        var scheduleName = NameSyntax.Canonicalize(
            schedule.ScheduleName,
            nameof(schedule.ScheduleName),
            maxLength: NameSyntax.ExtendedMaxLength
        );

        return session.QuerySingleAsync(
            "GetSchedule",
            cmd =>
            {
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Sql.NamespaceName, jobNamespace));
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Sql.JobNameFilter, jobName));
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Schedule.ScheduleName, scheduleName));
            },
            DbProjectionResolver.Resolve<GetScheduleResponse>(session.LedgerName),
            ct
        );
    }
}
