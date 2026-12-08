namespace Acta.AspNetCore;

/// <summary>
/// Body of <c>POST /tenants</c>. <see cref="TenantName"/> is a kebab-case name, folded to lowercase.
/// Registration is insert-or-return-existing: a new tenant is created Active, an existing one is returned untouched.
/// </summary>
internal sealed class RegisterTenantRequest
{
    /// <summary>The tenant's name.</summary>
    public string? TenantName { get; init; }

    /// <summary>The tenant's display name.</summary>
    public string? DisplayName { get; init; }

    /// <summary>The tenant's description; omitted or null stores none.</summary>
    public string? Description { get; init; }

    public RegisterTenantRequest(string? TenantName = null, string? DisplayName = null, string? Description = null)
    {
        this.TenantName = TenantName;
        this.DisplayName = DisplayName;
        this.Description = Description;
    }
}
