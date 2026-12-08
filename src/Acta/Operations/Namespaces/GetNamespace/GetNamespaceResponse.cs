using System.Text.Json.Serialization;

namespace Acta;

/// <summary>One namespace. An active namespace accepts enqueues and a suspended one rejects them.</summary>
public sealed class GetNamespaceResponse
{
    /// <summary>The namespace's internal id; the JSON omits it.</summary>
    [JsonIgnore]
    public int NamespaceId { get; init; }

    /// <summary>The namespace's name.</summary>
    public string JobNamespace { get; init; }

    /// <summary>The namespace's status.</summary>
    public NamespaceStatusCode Status { get; init; }

    /// <summary>The team that owns the namespace, when one is recorded.</summary>
    public string? OwnerTeam { get; init; }

    /// <summary>The namespace's description, when one is recorded.</summary>
    public string? Description { get; init; }

    /// <summary>The app version currently deployed in the namespace; null when no deploy has recorded one.</summary>
    public string? DeploymentVersion { get; init; }

    /// <summary>The namespace's version, which every change to it increments; the namespace update takes it as expectedVersion.</summary>
    public long Version { get; init; }

    public GetNamespaceResponse(
        int NamespaceId,
        string JobNamespace,
        NamespaceStatusCode Status,
        string? OwnerTeam,
        string? Description,
        string? DeploymentVersion,
        long Version
    )
    {
        this.NamespaceId = NamespaceId;
        this.JobNamespace = JobNamespace;
        this.Status = Status;
        this.OwnerTeam = OwnerTeam;
        this.Description = Description;
        this.DeploymentVersion = DeploymentVersion;
        this.Version = Version;
    }
}
