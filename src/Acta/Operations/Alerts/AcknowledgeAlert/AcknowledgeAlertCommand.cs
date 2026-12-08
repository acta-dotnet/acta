namespace Acta;

/// <summary>The alert an operator acknowledges, with their note and key for the audit event.</summary>
internal sealed class AcknowledgeAlertCommand
{
    public readonly AlertRef AlertRef;
    public readonly string? ReasonMessage;
    public readonly string? Actor;

    public AcknowledgeAlertCommand(AlertRef AlertRef, string? ReasonMessage, string? Actor)
    {
        this.AlertRef = AlertRef;
        this.ReasonMessage = ReasonMessage;
        this.Actor = Actor;
    }
}
