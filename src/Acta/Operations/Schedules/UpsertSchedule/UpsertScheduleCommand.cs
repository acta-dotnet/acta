namespace Acta;

/// <summary>Internal command for <see cref="UpsertScheduleHandler"/>.</summary>
internal sealed class UpsertScheduleCommand
{
    public readonly ScheduleLookup Schedule;
    public readonly UpsertScheduleRequest Request;
    public readonly string? Actor;

    public UpsertScheduleCommand(ScheduleLookup Schedule, UpsertScheduleRequest Request, string? Actor)
    {
        this.Schedule = Schedule;
        this.Request = Request;
        this.Actor = Actor;
    }
}
