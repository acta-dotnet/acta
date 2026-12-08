namespace Acta;

/// <summary>One namespace edit as the facade received it; null clears a field.</summary>
internal sealed class UpdateNamespaceCommand
{
    public readonly string NamespaceName;
    public readonly long ExpectedVersion;
    public readonly string? OwnerTeam;
    public readonly string? Description;
    public readonly string? ReasonMessage;
    public readonly string? Actor;

    public UpdateNamespaceCommand(
        string NamespaceName,
        long ExpectedVersion,
        string? OwnerTeam,
        string? Description,
        string? ReasonMessage,
        string? Actor
    )
    {
        this.NamespaceName = NamespaceName;
        this.ExpectedVersion = ExpectedVersion;
        this.OwnerTeam = OwnerTeam;
        this.Description = Description;
        this.ReasonMessage = ReasonMessage;
        this.Actor = Actor;
    }
}
