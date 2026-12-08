using System.Text.Json.Serialization;

namespace Acta;

/// <summary>A job in the lineage map: the job the map is about, or one of its ancestors.</summary>
public sealed class GetJobLineageMapNode
{
    /// <summary>The job's internal id; the JSON omits it and carries jobRef.</summary>
    [JsonIgnore]
    public long JobId { get; init; }

    /// <summary>The job's ref; on a named ledger, its address.</summary>
    public JobRef JobRef { get; init; }

    /// <summary>The namespace of the job's definition.</summary>
    public string JobNamespace { get; init; }

    /// <summary>The name of the job's definition.</summary>
    public string JobName { get; init; }

    /// <summary>The job's status.</summary>
    public JobStatusCode Status { get; init; }

    /// <summary>The parent job's internal id; the JSON omits it and carries parentJobRef.</summary>
    [JsonIgnore]
    public long? ParentJobId { get; init; }

    /// <summary>The ref of the job that started this one as a child; null for a job without a parent.</summary>
    public JobRef? ParentJobRef { get; init; }

    /// <summary>The lineage root job's internal id; the JSON omits it and carries lineageRootJobRef.</summary>
    [JsonIgnore]
    public long? LineageRootJobId { get; init; }

    /// <summary>The ref of the job at the root of the lineage this job belongs to; null for a root job.</summary>
    public JobRef? LineageRootJobRef { get; init; }

    /// <summary>When the row was created, in UTC.</summary>
    public DateTime CreatedAtUtc { get; init; }

    /// <summary>When the row last changed, in UTC.</summary>
    public DateTime ModifiedAtUtc { get; init; }

    public GetJobLineageMapNode(
        long JobId,
        JobRef JobRef,
        string JobNamespace,
        string JobName,
        JobStatusCode Status,
        long? ParentJobId,
        JobRef? ParentJobRef,
        long? LineageRootJobId,
        JobRef? LineageRootJobRef,
        DateTime CreatedAtUtc,
        DateTime ModifiedAtUtc
    )
    {
        this.JobId = JobId;
        this.JobRef = JobRef;
        this.JobNamespace = JobNamespace;
        this.JobName = JobName;
        this.Status = Status;
        this.ParentJobId = ParentJobId;
        this.ParentJobRef = ParentJobRef;
        this.LineageRootJobId = LineageRootJobId;
        this.LineageRootJobRef = LineageRootJobRef;
        this.CreatedAtUtc = CreatedAtUtc;
        this.ModifiedAtUtc = ModifiedAtUtc;
    }
}
