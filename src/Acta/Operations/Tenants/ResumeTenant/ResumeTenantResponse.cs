namespace Acta;

/// <summary>What resuming a tenant did, and the tenant's version after the attempt.</summary>
public sealed class ResumeTenantResponse : IControlResponse
{
    /// <summary>What the call did: applied; already-in-state, when it was already as asked; or not-found.</summary>
    public ControlAction Action { get; init; }

    /// <summary>The tenant's version after the call; null when the tenant was not found.</summary>
    public long? Version { get; init; }

    public ResumeTenantResponse(ControlAction Action, long? Version)
    {
        this.Action = Action;
        this.Version = Version;
    }
}
