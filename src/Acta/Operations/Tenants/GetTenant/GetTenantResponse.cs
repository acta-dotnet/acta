using System.Text.Json.Serialization;

namespace Acta;

/// <summary>One tenant. An enqueue that names an active tenant is accepted, and one that names a suspended tenant is rejected.</summary>
public sealed class GetTenantResponse
{
    /// <summary>The tenant's internal id; the JSON omits it and carries tenantName.</summary>
    [JsonIgnore]
    public int TenantId { get; init; }

    /// <summary>The tenant's name.</summary>
    public string TenantName { get; init; }

    /// <summary>The tenant's display name.</summary>
    public string? DisplayName { get; init; }

    /// <summary>The tenant's description, when one is recorded.</summary>
    public string? Description { get; init; }

    /// <summary>The tenant's status.</summary>
    public TenantStatusCode Status { get; init; }

    /// <summary>When the row was created, in UTC.</summary>
    public DateTime CreatedAtUtc { get; init; }

    /// <summary>When the row last changed, in UTC.</summary>
    public DateTime ModifiedAtUtc { get; init; }

    /// <summary>The tenant's version, which every change to it increments; the tenant update takes it as expectedVersion.</summary>
    public long Version { get; init; }

    public GetTenantResponse(
        int TenantId,
        string TenantName,
        string? DisplayName,
        string? Description,
        TenantStatusCode Status,
        DateTime CreatedAtUtc,
        DateTime ModifiedAtUtc,
        long Version
    )
    {
        this.TenantId = TenantId;
        this.TenantName = TenantName;
        this.DisplayName = DisplayName;
        this.Description = Description;
        this.Status = Status;
        this.CreatedAtUtc = CreatedAtUtc;
        this.ModifiedAtUtc = ModifiedAtUtc;
        this.Version = Version;
    }
}
