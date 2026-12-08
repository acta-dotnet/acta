namespace Acta;

/// <summary>What updating a namespace did, and the namespace's version after the attempt.</summary>
public sealed class UpdateNamespaceResponse : IControlResponse
{
    /// <summary>What the call did: applied; version-conflict, when the expected version is stale; or not-found.</summary>
    public ControlAction Action { get; init; }

    /// <summary>The namespace's version after the call; on a version conflict, the version it has now; null when the namespace was not found.</summary>
    public long? Version { get; init; }

    public UpdateNamespaceResponse(ControlAction Action, long? Version)
    {
        this.Action = Action;
        this.Version = Version;
    }
}
