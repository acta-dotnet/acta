using System.Text.Json.Serialization;

namespace Acta;

/// <summary>
/// One event in a page. It names what it is about by entity, entityId and subject; the subject and the refs and names beside them are
/// null when absent, or once their row is gone.
/// </summary>
/// <param name="LineageRootJobId">The lineage root job's internal id; the JSON omits it and carries lineageRootJobRef.</param>
/// <param name="DefinitionId">The internal id of the definition the event concerns; the JSON omits it.</param>
/// <param name="TenantId">The internal id of the tenant the event concerns; the JSON omits it and carries tenantName.</param>
/// <param name="WorkerId">The internal id of the worker the event names; the JSON omits it and carries workerRef.</param>
/// <param name="EventId">The event's id: unique; orders events of one timestamp for paging and promises no other order.</param>
/// <param name="EventCode">What happened, as a dotted code such as job.cancelled.</param>
/// <param name="CreatedAtUtc">When the row was created, in UTC.</param>
/// <param name="JobNamespace">The namespace the event was recorded in.</param>
/// <param name="Entity">The kind of thing the event is about.</param>
/// <param name="EntityId">The internal id of the thing the event is about; beside the event's own id it is the one internal id the API
/// carries, because a purged job's events still name it.</param>
/// <param name="Subject">The public identity of the thing the event is about: the ref of a job, a worker or an alert, the name of a
/// namespace or a tenant, a definition's jobNamespace/jobName, or a calendar's jobNamespace/calendarName, which names the
/// family and not the version.</param>
/// <param name="JobName">The name of the definition the event is about, or of the definition of the job it is about.</param>
/// <param name="JobRef">The ref of the job the event is about, when it is about a job.</param>
/// <param name="LineageRootJobRef">The ref of the job at the root of the event's job's lineage, the job itself for a root job, when the
/// event is about a job.</param>
/// <param name="TenantName">The tenant the job is about, when it names one.</param>
/// <param name="WorkerRef">The ref of the worker the event is about, when there is one: for <c>job.execution-orphaned</c> the dead worker whose attempt was reclaimed, not the worker whose recovery pass wrote it.</param>
/// <param name="ExecutionNumber">The job's execution number when the event was written: the attempt it belongs to, and for <c>schedule.admitted</c> the number before the firing it opens.</param>
/// <param name="DurationMs">How long the recorded work took, in milliseconds, when the event measures it.</param>
/// <param name="WaitMs">How long the execution sat due before a worker claimed it, in milliseconds, when the event measures it.</param>
/// <param name="Message">The event's message, when it has one.</param>
/// <param name="Actor">Who performed the action: the operator the verb's caller acted as, as text, or the job's own bare ref when its
/// handler reset its state or resolved an alert; null on an event the engine or a worker wrote, and when the operator was unknown.</param>
/// <param name="DetailsText">The event's details as text, when it has any.</param>
public sealed record ListEventsItem(
    [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)] long EventId,
    EventCode EventCode,
    DateTime CreatedAtUtc,
    string JobNamespace,
    EntityCode Entity,
    [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)] long EntityId,
    string? Subject,
    string? JobName,
    JobRef? JobRef,
    [property: JsonIgnore] long? LineageRootJobId,
    JobRef? LineageRootJobRef,
    [property: JsonIgnore] int? DefinitionId,
    [property: JsonIgnore] int? TenantId,
    string? TenantName,
    [property: JsonIgnore] int? WorkerId,
    WorkerRef? WorkerRef,
    long? ExecutionNumber,
    int? DurationMs,
    int? WaitMs,
    string? Message,
    string? Actor,
    string? DetailsText
);
