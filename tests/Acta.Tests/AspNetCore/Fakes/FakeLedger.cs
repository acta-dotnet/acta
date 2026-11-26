namespace Acta.Tests.AspNetCore.Fakes;

/// <summary>
/// <see cref="ILedger"/> over the found job: the job list is <see cref="Job"/> alone, the event list is empty, the
/// overview is a fixed set of counters, and no ledger is held until a test sets <see cref="Current"/>. The two list reads
/// record the query they were bound to.
/// </summary>
internal sealed class FakeLedger : ILedger
{
    public static readonly ListJobsItem Job = new(
        JobId: 42,
        JobRef: FakeJobs.FoundJobRef,
        JobNamespace: "billing",
        JobName: "send-invoice",
        TenantId: null,
        TenantName: null,
        ParentJobId: null,
        ParentJobRef: null,
        LineageRootJobId: null,
        LineageRootJobRef: null,
        IdempotencyKey: "ck-1",
        CorrelationKey: "trace-1",
        Status: JobStatusCode.Ready,
        Priority: JobPriorityCode.Normal,
        Lane: null,
        CreatedAtUtc: new DateTime(2026, 6, 12, 6, 0, 0, DateTimeKind.Utc),
        ModifiedAtUtc: new DateTime(2026, 6, 12, 6, 0, 0, DateTimeKind.Utc),
        NextRunAtUtc: null,
        ExecutionNumber: 0,
        FailureCount: 0
    );

    public FakeLedger()
    {
        ListJobs = (query, _) =>
        {
            LastJobsQuery = query;
            return query.Cursor is not null
                ? throw new InvalidPageCursorException("Cursor operation does not match this query.")
                : Task.FromResult(new ListJobsResponse([Job], null, false, 50, null));
        };
        ListEvents = (query, _) =>
        {
            LastEventsQuery = query;
            return Task.FromResult(new ListEventsResponse([], null, false, 50, query.IncludeTotal ? 0L : null));
        };
        GetOverview = static (query, _) => Task.FromResult(Overview(query));
    }

    public ListJobsQuery? LastJobsQuery { get; private set; }

    public ListEventsQuery? LastEventsQuery { get; private set; }

    public Func<ListJobsQuery, CancellationToken, Task<ListJobsResponse>> ListJobs { get; set; }

    public Func<ListEventsQuery, CancellationToken, Task<ListEventsResponse>> ListEvents { get; set; }

    public Func<GetOverviewQuery, CancellationToken, Task<GetOverviewResponse>> GetOverview { get; set; }

    public GetLedgerResponse? Current { get; set; }

    Task<ListJobsResponse> ILedger.ListJobsAsync(ListJobsQuery query, CancellationToken ct) => ListJobs(query, ct);

    Task<ListEventsResponse> ILedger.ListEventsAsync(ListEventsQuery query, CancellationToken ct) => ListEvents(query, ct);

    Task<GetOverviewResponse> ILedger.GetOverviewAsync(GetOverviewQuery query, CancellationToken ct) => GetOverview(query, ct);

    Task<GetLedgerResponse?> ILedger.GetAsync(CancellationToken ct) => Task.FromResult<GetLedgerResponse?>(null);

    private static GetOverviewResponse Overview(GetOverviewQuery query) =>
        query.JobNamespace is not null && query.JobNamespace.Any(ch => !char.IsAsciiLetterLower(ch) && !char.IsAsciiDigit(ch) && ch != '-')
            ? throw new InvalidQueryException("JobNamespace must be a kebab-case identifier.")
            : new GetOverviewResponse(3, 120, 1, 2, 4, 1, 1, 2, 5, 8, 90);
}
