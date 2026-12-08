namespace Acta;

/// <summary>One namespace suspension as the facade received it.</summary>
internal sealed class SuspendNamespaceCommand
{
    public readonly string NamespaceName;
    public readonly string? ReasonMessage;
    public readonly string? Actor;

    public SuspendNamespaceCommand(string NamespaceName, string? ReasonMessage, string? Actor)
    {
        this.NamespaceName = NamespaceName;
        this.ReasonMessage = ReasonMessage;
        this.Actor = Actor;
    }
}
