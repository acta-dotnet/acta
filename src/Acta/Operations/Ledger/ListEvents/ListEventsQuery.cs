namespace Acta;

/// <summary>
/// Filters and paging for <see cref="ILedger.ListEventsAsync"/>; newest first. Scopes: one job's timeline (<c>Job</c>; with
/// <c>IncludeChildren</c> its direct children's too, read in full for each page, so the cost grows with their number), one
/// subject (<c>Entity</c> with an optional <c>EntityId</c>), a namespace, an event code, a definition, a tenant by id or name (its
/// jobs' events and its own), a worker (the events it wrote and its lifecycle), and a created window (<c>CreatedFromUtc</c>
/// inclusive, <c>CreatedToUtc</c> exclusive). A job or worker filter that names nothing answers an empty page. <c>PageSize</c> null
/// defaults to 50 and clamps at 100; <c>Cursor</c> is the previous page's cursor; <c>IncludeTotal</c> needs a job or a subject.
/// </summary>
public sealed record ListEventsQuery(
    JobLookup? Job = null,
    string? JobNamespace = null,
    EventCode? EventCode = null,
    EntityKind? Entity = null,
    long? EntityId = null,
    int? DefinitionId = null,
    int? TenantId = null,
    string? TenantName = null,
    WorkerRef? Worker = null,
    DateTime? CreatedFromUtc = null,
    DateTime? CreatedToUtc = null,
    int? PageSize = null,
    string? Cursor = null,
    bool IncludeTotal = false,
    bool IncludeChildren = false
);
