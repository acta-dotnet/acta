namespace Acta;

/// <summary>Internal command for <see cref="RemoveScheduleHandler"/>.</summary>
internal sealed record RemoveScheduleCommand(ScheduleLookup Schedule, string? ReasonMessage, string? Actor);
