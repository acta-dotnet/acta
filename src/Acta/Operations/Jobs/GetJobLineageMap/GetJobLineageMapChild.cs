using System.Text.Json.Serialization;

namespace Acta;

/// <summary>A direct child of the focused Job, linkable to its own detail view.</summary>
public sealed class GetJobLineageMapChild
{
    /// <summary>The job's internal id; the JSON omits it and carries jobRef.</summary>
    [JsonIgnore]
    public long JobId { get; init; }

    /// <summary>The job's ref; on a named ledger, its address.</summary>
    public JobRef JobRef { get; init; }

    /// <summary>The name of the job's definition.</summary>
    public string JobName { get; init; }

    /// <summary>The job's status.</summary>
    public JobStatusCode Status { get; init; }

    /// <summary>When the row was created, in UTC.</summary>
    public DateTime CreatedAtUtc { get; init; }

    /// <summary>When the row last changed, in UTC.</summary>
    public DateTime ModifiedAtUtc { get; init; }

    /// <summary>The name the parent gave the child, the call's name or {map}/{key}; null for one it gave none.</summary>
    public string? ChildName { get; init; }

    /// <summary>Whether the child has children of its own.</summary>
    public bool HasChildren { get; init; }

    public GetJobLineageMapChild(
        long JobId,
        JobRef JobRef,
        string JobName,
        JobStatusCode Status,
        DateTime CreatedAtUtc,
        DateTime ModifiedAtUtc,
        string? ChildName = null,
        bool HasChildren = false
    )
    {
        this.JobId = JobId;
        this.JobRef = JobRef;
        this.JobName = JobName;
        this.Status = Status;
        this.CreatedAtUtc = CreatedAtUtc;
        this.ModifiedAtUtc = ModifiedAtUtc;
        this.ChildName = ChildName;
        this.HasChildren = HasChildren;
    }
}
