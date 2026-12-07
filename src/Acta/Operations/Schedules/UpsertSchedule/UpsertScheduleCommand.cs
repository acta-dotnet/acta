namespace Acta;

/// <summary>Internal command for <see cref="UpsertScheduleHandler"/>.</summary>
internal sealed record UpsertScheduleCommand(ScheduleLookup Schedule, UpsertScheduleRequest Request, string? Actor);
