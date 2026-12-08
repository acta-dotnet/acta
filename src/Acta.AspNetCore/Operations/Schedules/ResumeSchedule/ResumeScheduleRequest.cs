namespace Acta.AspNetCore;

/// <summary>Body of <c>POST /schedules/{jobNamespace}/{jobName}/{scheduleName}/resume</c>: the operator's reason, optional like the body itself.</summary>
internal sealed class ResumeScheduleRequest : IControlRequest
{
    /// <summary>Why the operator made this call, recorded on the event the call writes.</summary>
    public string? ReasonMessage { get; init; }

    public ResumeScheduleRequest(string? ReasonMessage = null)
    {
        this.ReasonMessage = ReasonMessage;
    }
}
