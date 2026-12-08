namespace Acta.AspNetCore;

/// <summary>Body of <c>POST /namespaces/{jobNamespace}/resume</c>: the operator's reason, optional like the body itself.</summary>
internal sealed class ResumeNamespaceRequest : IControlRequest
{
    /// <summary>Why the operator made this call, recorded on the event the call writes.</summary>
    public string? ReasonMessage { get; init; }

    public ResumeNamespaceRequest(string? ReasonMessage = null)
    {
        this.ReasonMessage = ReasonMessage;
    }
}
