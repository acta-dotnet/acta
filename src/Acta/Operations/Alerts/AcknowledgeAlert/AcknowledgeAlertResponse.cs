namespace Acta;

/// <summary>What acknowledging an alert did, and its timestamps after the attempt.</summary>
public sealed class AcknowledgeAlertResponse : IAlertControlResponse
{
    /// <summary>The alert's ref; on a named ledger, its address.</summary>
    public AlertRef AlertRef { get; init; }

    /// <summary>What the call did: applied, or not-found.</summary>
    public ControlAction Action { get; init; }

    /// <summary>When the alert was acknowledged, in UTC; null while it has not been.</summary>
    public DateTime? AcknowledgedAtUtc { get; init; }

    /// <summary>When the alert was resolved, in UTC; null while it is open.</summary>
    public DateTime? ResolvedAtUtc { get; init; }

    public AcknowledgeAlertResponse(AlertRef AlertRef, ControlAction Action, DateTime? AcknowledgedAtUtc, DateTime? ResolvedAtUtc)
    {
        this.AlertRef = AlertRef;
        this.Action = Action;
        this.AcknowledgedAtUtc = AcknowledgedAtUtc;
        this.ResolvedAtUtc = ResolvedAtUtc;
    }

    long? IControlResponse.Version => null;
}
