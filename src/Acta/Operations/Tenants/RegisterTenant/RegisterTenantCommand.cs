namespace Acta;

/// <summary>One tenant registration as the facade received it.</summary>
internal sealed class RegisterTenantCommand
{
    public readonly string TenantName;
    public readonly string? DisplayName;
    public readonly string? Description;

    public RegisterTenantCommand(string TenantName, string? DisplayName, string? Description)
    {
        this.TenantName = TenantName;
        this.DisplayName = DisplayName;
        this.Description = Description;
    }
}
