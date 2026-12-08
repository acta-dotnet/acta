namespace Acta.AspNetCore;

/// <summary>Body of the namespace update, which replaces its owner team and description: a member left out or null is cleared.</summary>
internal sealed class UpdateNamespaceRequest : IControlRequest
{
    /// <summary>The team that owns the namespace; omitted or null stores none.</summary>
    public string? OwnerTeam { get; init; }

    /// <summary>The namespace's description; omitted or null stores none.</summary>
    public string? Description { get; init; }

    /// <summary>
    /// The version as the caller last read it; when the row has another version the call answers
    /// version-conflict and changes nothing.
    /// </summary>
    public long? ExpectedVersion { get; init; }

    /// <summary>Why the operator made this call, recorded on the event the call writes.</summary>
    public string? ReasonMessage { get; init; }

    public UpdateNamespaceRequest(
        string? OwnerTeam = null,
        string? Description = null,
        long? ExpectedVersion = null,
        string? ReasonMessage = null
    )
    {
        this.OwnerTeam = OwnerTeam;
        this.Description = Description;
        this.ExpectedVersion = ExpectedVersion;
        this.ReasonMessage = ReasonMessage;
    }
}
