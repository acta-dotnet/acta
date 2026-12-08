namespace Acta.AspNetCore;

/// <summary>Body of <c>POST /alerts/{alertRef}/acknowledge</c>: the operator's reason, optional like the body itself.</summary>
internal sealed class AcknowledgeAlertRequest : IControlRequest
{
    /// <summary>Why the operator made this call, recorded on the event the call writes.</summary>
    public string? ReasonMessage { get; init; }

    public AcknowledgeAlertRequest(string? ReasonMessage = null)
    {
        this.ReasonMessage = ReasonMessage;
    }
}
