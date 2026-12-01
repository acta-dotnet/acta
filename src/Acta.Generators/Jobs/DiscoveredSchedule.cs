using System;
using System.Collections.Immutable;

namespace Acta.Generators;

internal sealed record DiscoveredSchedule(
    string JobName,
    string ScheduleName,
    string Expression,
    string? TimeZoneId,
    byte MisfireStrategyId,
    // This, FullBehaviorName and ExpireActionName: the declarable code member the id names, or null.
    string? MisfireStrategyName,
    string ExpressionKindName,
    string? Description,
    ImmutableArray<string> Environments,
    int MaxOutstanding,
    byte FullBehaviorId,
    string? FullBehaviorName,
    int? ExpireAfterSeconds,
    byte ExpireActionId,
    string? ExpireActionName,
    string? CalendarName,
    string? AvailabilityName,
    string? StartAtUtcText,
    string? EndBeforeUtcText,
    DateTime? StartAtUtc,
    DateTime? EndBeforeUtc
);
