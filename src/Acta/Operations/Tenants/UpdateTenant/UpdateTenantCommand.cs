namespace Acta;

/// <summary>One tenant edit as the facade received it; null clears a field.</summary>
internal sealed class UpdateTenantCommand
{
    public readonly string TenantName;
    public readonly long ExpectedVersion;
    public readonly string? DisplayName;
    public readonly string? Description;
    public readonly string? ReasonMessage;
    public readonly string? Actor;

    public UpdateTenantCommand(
        string TenantName,
        long ExpectedVersion,
        string? DisplayName,
        string? Description,
        string? ReasonMessage,
        string? Actor
    )
    {
        this.TenantName = TenantName;
        this.ExpectedVersion = ExpectedVersion;
        this.DisplayName = DisplayName;
        this.Description = Description;
        this.ReasonMessage = ReasonMessage;
        this.Actor = Actor;
    }
}
