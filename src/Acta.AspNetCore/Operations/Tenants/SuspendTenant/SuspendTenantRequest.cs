namespace Acta.AspNetCore;

/// <summary>Body of <c>POST /tenants/{tenantName}/suspend</c>: the operator's reason, optional like the body itself.</summary>
internal sealed class SuspendTenantRequest : IControlRequest
{
    /// <summary>Why the operator made this call, recorded on the event the call writes.</summary>
    public string? ReasonMessage { get; init; }

    public SuspendTenantRequest(string? ReasonMessage = null)
    {
        this.ReasonMessage = ReasonMessage;
    }
}
