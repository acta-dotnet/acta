namespace Acta;

/// <summary>What retiring a definition did, and the definition's version after the attempt.</summary>
public sealed class RetireDefinitionResponse : IDefinitionControlResponse
{
    /// <summary>What the call did: applied; version-conflict, when the expected version is stale; or not-found.</summary>
    public ControlAction Action { get; init; }

    /// <summary>The definition's version after the call; on a version conflict, the version it has now; null when the definition was not found.</summary>
    public long? Version { get; init; }

    public RetireDefinitionResponse(ControlAction Action, long? Version)
    {
        this.Action = Action;
        this.Version = Version;
    }
}
