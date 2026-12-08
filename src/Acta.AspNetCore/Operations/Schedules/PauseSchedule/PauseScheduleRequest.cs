namespace Acta.AspNetCore;

/// <summary>Optional body of the schedule pause: when the pause should end, and a reason.</summary>
internal sealed class PauseScheduleRequest : IControlRequest
{
    /// <summary>When the pause should end, in UTC; omit it to pause until the schedule is resumed.</summary>
    public DateTime? PausedUntilUtc { get; init; }

    /// <summary>Why the operator made this call, recorded on the event the call writes.</summary>
    public string? ReasonMessage { get; init; }

    public PauseScheduleRequest(DateTime? PausedUntilUtc = null, string? ReasonMessage = null)
    {
        this.PausedUntilUtc = PausedUntilUtc;
        this.ReasonMessage = ReasonMessage;
    }
}
