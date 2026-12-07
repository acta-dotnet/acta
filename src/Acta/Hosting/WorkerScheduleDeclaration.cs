using System.Collections.Immutable;

namespace Acta;

/// <summary>
/// A code-first schedule declared on <see cref="IWorkerBuilder"/>, targeting a job in the worker's manifest either by
/// canonical <see cref="JobName"/> or by <see cref="InputType"/>. Folded into <see cref="JobDescriptor.Schedules"/> by
/// <see cref="CatalogScheduleMerger"/> during descriptor collection.
/// </summary>
internal sealed record WorkerScheduleDeclaration(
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
