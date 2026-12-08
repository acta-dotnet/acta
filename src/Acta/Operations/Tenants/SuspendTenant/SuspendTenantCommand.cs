namespace Acta;

/// <summary>One tenant suspension as the facade received it.</summary>
internal sealed class SuspendTenantCommand
{
    public readonly string TenantName;
    public readonly string? ReasonMessage;
    public readonly string? Actor;

    public SuspendTenantCommand(string TenantName, string? ReasonMessage, string? Actor)
    {
        this.TenantName = TenantName;
        this.ReasonMessage = ReasonMessage;
        this.Actor = Actor;
    }
}
