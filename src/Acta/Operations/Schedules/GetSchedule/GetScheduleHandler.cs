namespace Acta;

/// <summary><see cref="ISchedules.GetAsync"/>: canonicalizes the path, then one point read in any status.</summary>
internal sealed class GetScheduleHandler(IDbSession session)
{
    public Task<GetScheduleResponse?> HandleAsync(GetScheduleQuery query, CancellationToken ct)
    {
        var (jobNamespace, jobName, scheduleName) = ScheduleControl.Names(query.Schedule);
        return session.QuerySingleAsync(
            "GetSchedule",
            cmd =>
            {
                cmd.Add(session.Dialect, ActaSchema.Namespace.NamespaceName, jobNamespace);
                cmd.Add(session.Dialect, ActaSchema.Sql.JobNameFilter, jobName);
                cmd.Add(session.Dialect, ActaSchema.Schedule.ScheduleName, scheduleName);
            },
            DbProjectionResolver.Resolve<GetScheduleResponse>(session.LedgerName),
            ct
        );
    }
}
