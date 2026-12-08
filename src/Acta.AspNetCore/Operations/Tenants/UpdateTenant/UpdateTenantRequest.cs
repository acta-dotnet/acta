namespace Acta.AspNetCore;

/// <summary>Body of the tenant update, which replaces its display name and description: a member left out or null is cleared.</summary>
internal sealed class UpdateTenantRequest : IControlRequest
{
    /// <summary>The tenant's display name.</summary>
    public string? DisplayName { get; init; }

    /// <summary>The tenant's description; omitted or null stores none.</summary>
    public string? Description { get; init; }

    /// <summary>
    /// The version as the caller last read it; when the row has another version the call answers
    /// version-conflict and changes nothing.
    /// </summary>
    public long? ExpectedVersion { get; init; }

    /// <summary>Why the operator made this call, recorded on the event the call writes.</summary>
    public string? ReasonMessage { get; init; }

    public UpdateTenantRequest(
        string? DisplayName = null,
        string? Description = null,
        long? ExpectedVersion = null,
        string? ReasonMessage = null
    )
    {
        this.DisplayName = DisplayName;
        this.Description = Description;
        this.ExpectedVersion = ExpectedVersion;
        this.ReasonMessage = ReasonMessage;
    }
}
