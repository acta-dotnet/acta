using System.Text.Json.Serialization;

namespace Acta;

/// <summary>
/// One event in a page. It names what it is about by entity, entityId and subject; the subject and the refs and names beside them are
/// null when absent, or once their row is gone.
/// </summary>
public sealed class ListEventsItem
{
    /// <summary>The event's id: unique; orders events of one timestamp for paging and promises no other order.</summary>
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)]
    public long EventId { get; init; }

    /// <summary>What happened, as a dotted code such as job.cancelled.</summary>
    public EventCode EventCode { get; init; }

    /// <summary>When the row was created, in UTC.</summary>
    public DateTime CreatedAtUtc { get; init; }

    /// <summary>The namespace the event was recorded in.</summary>
    public string JobNamespace { get; init; }

    /// <summary>The kind of thing the event is about.</summary>
    public EntityCode Entity { get; init; }

    /// <summary>The internal id of the thing the event is about; beside the event's own id it is the one internal id the API carries, because a purged job's events still name it.</summary>
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)]
    public long EntityId { get; init; }

    /// <summary>The public identity of the thing the event is about: the ref of a job, a worker or an alert, the name of a namespace or a tenant, a definition's jobNamespace/jobName, or a calendar's jobNamespace/calendarName, which names the family and not the version.</summary>
    public string? Subject { get; init; }

    /// <summary>The name of the definition the event is about, or of the definition of the job it is about.</summary>
    public string? JobName { get; init; }

    /// <summary>The ref of the job the event is about, when it is about a job.</summary>
    public JobRef? JobRef { get; init; }

    /// <summary>The lineage root job's internal id; the JSON omits it and carries lineageRootJobRef.</summary>
    [JsonIgnore]
    public long? LineageRootJobId { get; init; }

    /// <summary>The ref of the job at the root of the event's job's lineage, the job itself for a root job, when the event is about a job.</summary>
    public JobRef? LineageRootJobRef { get; init; }

    /// <summary>The internal id of the definition the event concerns; the JSON omits it.</summary>
    [JsonIgnore]
    public int? DefinitionId { get; init; }

    /// <summary>The internal id of the tenant the event concerns; the JSON omits it and carries tenantName.</summary>
    [JsonIgnore]
    public int? TenantId { get; init; }

    /// <summary>The tenant the job is about, when it names one.</summary>
    public string? TenantName { get; init; }

    /// <summary>The internal id of the worker the event names; the JSON omits it and carries workerRef.</summary>
    [JsonIgnore]
    public int? WorkerId { get; init; }

    /// <summary>The ref of the worker the event is about, when there is one: for <c>job.execution-orphaned</c> the dead worker whose attempt was reclaimed, not the worker whose recovery pass wrote it.</summary>
    public WorkerRef? WorkerRef { get; init; }

    /// <summary>The job's execution number when the event was written: the attempt it belongs to, and for <c>schedule.admitted</c> the number before the firing it opens.</summary>
    public long? ExecutionNumber { get; init; }

    /// <summary>How long the recorded work took, in milliseconds, when the event measures it.</summary>
    public int? DurationMs { get; init; }

    /// <summary>How long the execution sat due before a worker claimed it, in milliseconds, when the event measures it.</summary>
    public int? WaitMs { get; init; }

    /// <summary>The event's message, when it has one.</summary>
    public string? Message { get; init; }

    /// <summary>Who performed the action: the operator the verb's caller acted as, as text, or the job's own bare ref when its handler reset its state or resolved an alert; null on an event the engine or a worker wrote, and when the operator was unknown.</summary>
    public string? Actor { get; init; }

    /// <summary>The event's details as text, when it has any.</summary>
    public string? DetailsText { get; init; }

    public ListEventsItem(
        long EventId,
        EventCode EventCode,
        DateTime CreatedAtUtc,
        string JobNamespace,
        EntityCode Entity,
        long EntityId,
        string? Subject,
        string? JobName,
        JobRef? JobRef,
        long? LineageRootJobId,
        JobRef? LineageRootJobRef,
        int? DefinitionId,
        int? TenantId,
        string? TenantName,
        int? WorkerId,
        WorkerRef? WorkerRef,
        long? ExecutionNumber,
        int? DurationMs,
        int? WaitMs,
        string? Message,
        string? Actor,
        string? DetailsText
    )
    {
        this.EventId = EventId;
        this.EventCode = EventCode;
        this.CreatedAtUtc = CreatedAtUtc;
        this.JobNamespace = JobNamespace;
        this.Entity = Entity;
        this.EntityId = EntityId;
        this.Subject = Subject;
        this.JobName = JobName;
        this.JobRef = JobRef;
        this.LineageRootJobId = LineageRootJobId;
        this.LineageRootJobRef = LineageRootJobRef;
        this.DefinitionId = DefinitionId;
        this.TenantId = TenantId;
        this.TenantName = TenantName;
        this.WorkerId = WorkerId;
        this.WorkerRef = WorkerRef;
        this.ExecutionNumber = ExecutionNumber;
        this.DurationMs = DurationMs;
        this.WaitMs = WaitMs;
        this.Message = Message;
        this.Actor = Actor;
        this.DetailsText = DetailsText;
    }
}
