namespace Acta;

/// <summary>Internal command for <see cref="RemoveScheduleHandler"/>.</summary>
internal sealed class RemoveScheduleCommand
{
    public readonly ScheduleLookup Schedule;
    public readonly string? ReasonMessage;
    public readonly string? Actor;

    public RemoveScheduleCommand(ScheduleLookup Schedule, string? ReasonMessage, string? Actor)
    {
        this.Schedule = Schedule;
        this.ReasonMessage = ReasonMessage;
        this.Actor = Actor;
    }
}
