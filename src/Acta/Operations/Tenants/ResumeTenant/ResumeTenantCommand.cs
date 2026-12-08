namespace Acta;

/// <summary>One tenant resumption as the facade received it.</summary>
internal sealed class ResumeTenantCommand
{
    public readonly string TenantName;
    public readonly string? ReasonMessage;
    public readonly string? Actor;

    public ResumeTenantCommand(string TenantName, string? ReasonMessage, string? Actor)
    {
        this.TenantName = TenantName;
        this.ReasonMessage = ReasonMessage;
        this.Actor = Actor;
    }
}
