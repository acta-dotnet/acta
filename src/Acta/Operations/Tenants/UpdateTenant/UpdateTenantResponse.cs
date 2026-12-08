namespace Acta;

/// <summary>What updating a tenant did, and the tenant's version after the attempt.</summary>
public sealed class UpdateTenantResponse : IControlResponse
{
    /// <summary>What the call did: applied; version-conflict, when the expected version is stale; or not-found.</summary>
    public ControlAction Action { get; init; }

    /// <summary>The tenant's version after the call; on a version conflict, the version it has now; null when the tenant was not found.</summary>
    public long? Version { get; init; }

    public UpdateTenantResponse(ControlAction Action, long? Version)
    {
        this.Action = Action;
        this.Version = Version;
    }
}
