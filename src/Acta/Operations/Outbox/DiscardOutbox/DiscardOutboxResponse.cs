namespace Acta;

/// <summary>What parking a discard of a source's quarantined rows did.</summary>
public sealed class DiscardOutboxResponse : IOutboxControlResponse
{
    /// <summary>What the call did; accepted means the command is stored and the next relay pass applies it.</summary>
    public ControlAction Action { get; init; }

    /// <summary>On a rejection, when the earlier command still waiting to be applied was stored, in UTC; null otherwise.</summary>
    public DateTime? PendingSinceUtc { get; init; }

    public DiscardOutboxResponse(ControlAction Action, DateTime? PendingSinceUtc)
    {
        this.Action = Action;
        this.PendingSinceUtc = PendingSinceUtc;
    }

    long? IControlResponse.Version => null;
}
