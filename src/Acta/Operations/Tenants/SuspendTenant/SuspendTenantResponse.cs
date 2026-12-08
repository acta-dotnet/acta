namespace Acta;

/// <summary>What suspending a tenant did, and the tenant's version after the attempt.</summary>
public sealed class SuspendTenantResponse : IControlResponse
{
    /// <summary>What the call did: applied; already-in-state, when it was already as asked; or not-found.</summary>
    public ControlAction Action { get; init; }

    /// <summary>The tenant's version after the call; null when the tenant was not found.</summary>
    public long? Version { get; init; }

    public SuspendTenantResponse(ControlAction Action, long? Version)
    {
        this.Action = Action;
        this.Version = Version;
    }
}
