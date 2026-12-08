namespace Acta;

/// <summary>One namespace resumption as the facade received it.</summary>
internal sealed class ResumeNamespaceCommand
{
    public readonly string NamespaceName;
    public readonly string? ReasonMessage;
    public readonly string? Actor;

    public ResumeNamespaceCommand(string NamespaceName, string? ReasonMessage, string? Actor)
    {
        this.NamespaceName = NamespaceName;
        this.ReasonMessage = ReasonMessage;
        this.Actor = Actor;
    }
}
