using System.Collections.Immutable;

namespace Acta;

/// <summary>
/// A code-first schedule declared on <see cref="IWorkerBuilder"/>, targeting a job in the worker's manifest either by
/// canonical <see cref="JobName"/> or by <see cref="InputType"/>. Folded into <see cref="JobDescriptor.Schedules"/> by
/// <see cref="CatalogScheduleMerger"/> during descriptor collection.
/// </summary>
internal sealed class WorkerScheduleDeclaration
{
    public readonly string? JobName;
    public readonly Type? InputType;
    public readonly string ScheduleName;
    public readonly string Expression;
    public readonly ScheduleExpressionKindCode ExpressionKind;
    public readonly string TimeZoneId;
    public readonly MisfireStrategyCode MisfireStrategy;
    public readonly int MaxOutstanding;
    public readonly ScheduleFullBehaviorCode FullBehavior;
    public readonly int? ExpireAfterSeconds;
    public readonly ScheduleExpireActionCode ExpireAction;
    public readonly string? AvailabilityCalendarName;
    public readonly DateTime? StartAtUtc;
    public readonly DateTime? EndBeforeUtc;
    public readonly string? Description;
    public readonly ImmutableArray<string> Environments;

    public WorkerScheduleDeclaration(
        string? JobName,
        Type? InputType,
        string ScheduleName,
        string Expression,
        ScheduleExpressionKindCode ExpressionKind,
        string TimeZoneId,
        MisfireStrategyCode MisfireStrategy,
        int MaxOutstanding,
        ScheduleFullBehaviorCode FullBehavior,
        int? ExpireAfterSeconds,
        ScheduleExpireActionCode ExpireAction,
        string? AvailabilityCalendarName,
        DateTime? StartAtUtc,
        DateTime? EndBeforeUtc,
        string? Description,
        ImmutableArray<string> Environments
    )
    {
        this.JobName = JobName;
        this.InputType = InputType;
        this.ScheduleName = ScheduleName;
        this.Expression = Expression;
        this.ExpressionKind = ExpressionKind;
        this.TimeZoneId = TimeZoneId;
        this.MisfireStrategy = MisfireStrategy;
        this.MaxOutstanding = MaxOutstanding;
        this.FullBehavior = FullBehavior;
        this.ExpireAfterSeconds = ExpireAfterSeconds;
        this.ExpireAction = ExpireAction;
        this.AvailabilityCalendarName = AvailabilityCalendarName;
        this.StartAtUtc = StartAtUtc;
        this.EndBeforeUtc = EndBeforeUtc;
        this.Description = Description;
        this.Environments = Environments;
    }

    internal ScheduleDescriptor ToDescriptor(string resolvedJobName) =>
        new(
            JobName: resolvedJobName,
            ScheduleName: ScheduleName,
            Expression: Expression,
            TimeZoneId: TimeZoneId,
            MisfireStrategy: MisfireStrategy,
            ExpressionKind: ExpressionKind,
            Description: Description,
            Environments: Environments,
            MaxOutstanding: MaxOutstanding,
            FullBehavior: FullBehavior,
            ExpireAfterSeconds: ExpireAfterSeconds,
            ExpireAction: ExpireAction,
            AvailabilityCalendarName: AvailabilityCalendarName,
            StartAtUtc: StartAtUtc,
            EndBeforeUtc: EndBeforeUtc
        );
}
