namespace Acta;

/// <summary>The schedule to pause: indefinitely when <c>UntilUtc</c> is null, else until that instant.</summary>
internal sealed class PauseScheduleCommand
{
    public readonly ScheduleLookup Schedule;
    public readonly DateTime? UntilUtc;
    public readonly string? ReasonMessage;
    public readonly string? Actor;

    public PauseScheduleCommand(ScheduleLookup Schedule, DateTime? UntilUtc, string? ReasonMessage, string? Actor)
    {
        this.Schedule = Schedule;
        this.UntilUtc = UntilUtc;
        this.ReasonMessage = ReasonMessage;
        this.Actor = Actor;
    }
}
