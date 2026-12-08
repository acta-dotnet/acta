namespace Acta;

/// <summary>The schedule to resume, with the operator's note and key for the audit event.</summary>
internal sealed class ResumeScheduleCommand
{
    public readonly ScheduleLookup Schedule;
    public readonly string? ReasonMessage;
    public readonly string? Actor;

    public ResumeScheduleCommand(ScheduleLookup Schedule, string? ReasonMessage, string? Actor)
    {
        this.Schedule = Schedule;
        this.ReasonMessage = ReasonMessage;
        this.Actor = Actor;
    }
}
