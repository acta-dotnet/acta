namespace Acta;

/// <summary>What resuming a namespace did, and the namespace's version after the attempt.</summary>
public sealed class ResumeNamespaceResponse : IControlResponse
{
    /// <summary>What the call did: applied; already-in-state, when it was already as asked; or not-found.</summary>
    public ControlAction Action { get; init; }

    /// <summary>The namespace's version after the call; null when the namespace was not found.</summary>
    public long? Version { get; init; }

    public ResumeNamespaceResponse(ControlAction Action, long? Version)
    {
        this.Action = Action;
        this.Version = Version;
    }
}
