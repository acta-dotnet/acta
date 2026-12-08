namespace Acta;

/// <summary>What removing a dynamic recurring schedule did.</summary>
public sealed class RemoveScheduleResponse : IControlResponse
{
    /// <summary>What the call did: applied, rejected (for a code-declared schedule), or not-found.</summary>
    public ControlAction Action { get; init; }

    /// <summary>The schedule's version prior to removal, or the declared schedule's version when rejected; null when not found.</summary>
    public long? Version { get; init; }

    /// <summary>Why the removal was refused when action is rejected; null otherwise.</summary>
    public string? Reason { get; init; }

    public RemoveScheduleResponse(ControlAction Action, long? Version, string? Reason = null)
    {
        this.Action = Action;
        this.Version = Version;
        this.Reason = Reason;
    }
}
