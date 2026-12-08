namespace Acta;

/// <summary>
/// Finds the live schedule a path names, through the definition to the schedule's own key, with the database clock a
/// verb decides against. Null when the namespace, the definition, or the live schedule is absent; each surfaces as
/// NotFound.
/// </summary>
internal sealed class GetScheduleTargetHandler(IDbSession session, IActaClock clock)
{
    public async ValueTask<GetScheduleTargetResponse?> HandleAsync(GetScheduleTargetQuery query, CancellationToken ct)
    {
        var (jobNamespace, jobName, scheduleName) = ScheduleControl.Names(query.Schedule);
        var row = await session.QuerySingleAsync(
            "GetScheduleTarget",
            cmd =>
            {
                cmd.Add(session.Dialect, ActaSchema.Namespace.NamespaceName, jobNamespace);
                cmd.Add(session.Dialect, ActaSchema.Sql.JobNameFilter, jobName);
                cmd.Add(session.Dialect, ActaSchema.Schedule.ScheduleName, scheduleName);
            },
            DbProjectionResolver.Resolve<GetScheduleTargetRow>(),
            ct
        );
        if (row is null)
        {
            return null;
        }

        var nowUtc = await clock.GetUtcNowAsync(ct);
        return new GetScheduleTargetResponse(
            row.ScheduleId,
            row.JobId,
            row.NamespaceId,
            row.NamespaceStatus,
            nowUtc,
            row.ScheduleName,
            row.Status,
            row.PausedUntilUtc,
            row.NextOccurrenceAtUtc,
            row.Version,
            row.MaxOutstanding,
            row.OutstandingCount,
            row.StateVersion,
            new ScheduleTiming(
                row.Expression,
                row.ExpressionKind,
                row.TimeZoneId,
                row.IntervalAnchorAtUtc,
                row.AvailabilityCalendarName,
                row.StartAtUtc,
                row.EndBeforeUtc
            ),
            row.TenantStatus
        );
    }
}

/// <summary>
/// The live schedule a path names, with its identity, its namespace's status, its slot, null when it has none, its
/// timing with the calendar names it binds, and the capacity a per-occurrence trigger charges against, at the state
/// version it was read.
/// </summary>
[DbProjection(ByName = true)]
internal sealed class GetScheduleTargetRow
{
    public readonly int ScheduleId;
    public readonly long? JobId;
    public readonly int NamespaceId;
    public readonly NamespaceStatusCode NamespaceStatus;
    public readonly string ScheduleName;
    public readonly string Expression;
    public readonly string? TimeZoneId;
    public readonly ScheduleExpressionKindCode ExpressionKind;
    public readonly DateTime? NextOccurrenceAtUtc;
    public readonly ScheduleStatusCode Status;
    public readonly DateTime? PausedUntilUtc;
    public readonly long Version;
    public readonly int MaxOutstanding;
    public readonly int OutstandingCount;
    public readonly long StateVersion;
    public readonly DateTime? IntervalAnchorAtUtc;
    public readonly string? AvailabilityCalendarName;
    public readonly DateTime? StartAtUtc;
    public readonly DateTime? EndBeforeUtc;
    public readonly TenantStatusCode? TenantStatus;

    public GetScheduleTargetRow(
        int ScheduleId,
        long? JobId,
        int NamespaceId,
        NamespaceStatusCode NamespaceStatus,
        string ScheduleName,
        string Expression,
        string? TimeZoneId,
        ScheduleExpressionKindCode ExpressionKind,
        DateTime? NextOccurrenceAtUtc,
        ScheduleStatusCode Status,
        DateTime? PausedUntilUtc,
        long Version,
        int MaxOutstanding,
        int OutstandingCount,
        long StateVersion,
        DateTime? IntervalAnchorAtUtc,
        string? AvailabilityCalendarName,
        DateTime? StartAtUtc,
        DateTime? EndBeforeUtc,
        TenantStatusCode? TenantStatus
    )
    {
        this.ScheduleId = ScheduleId;
        this.JobId = JobId;
        this.NamespaceId = NamespaceId;
        this.NamespaceStatus = NamespaceStatus;
        this.ScheduleName = ScheduleName;
        this.Expression = Expression;
        this.TimeZoneId = TimeZoneId;
        this.ExpressionKind = ExpressionKind;
        this.NextOccurrenceAtUtc = NextOccurrenceAtUtc;
        this.Status = Status;
        this.PausedUntilUtc = PausedUntilUtc;
        this.Version = Version;
        this.MaxOutstanding = MaxOutstanding;
        this.OutstandingCount = OutstandingCount;
        this.StateVersion = StateVersion;
        this.IntervalAnchorAtUtc = IntervalAnchorAtUtc;
        this.AvailabilityCalendarName = AvailabilityCalendarName;
        this.StartAtUtc = StartAtUtc;
        this.EndBeforeUtc = EndBeforeUtc;
        this.TenantStatus = TenantStatus;
    }
}
