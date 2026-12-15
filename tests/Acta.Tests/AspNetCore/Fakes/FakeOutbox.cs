namespace Acta.Tests.AspNetCore.Fakes;

/// <summary>
/// <see cref="IOutbox"/> with one known source, "billing": local, relayed by its own permanent slot job, with one quarantined row.
/// A quarantine listing outside "billing" throws the non-local error like production. The verbs accept, except that a name
/// that is no namespace name throws the name validation error production throws, a namespace of "missing" reports not
/// found, and "rejected" a pending-command rejection.
/// </summary>
internal sealed class FakeOutbox : ActingFake<FakeOutbox>, IOutbox
{
    public static readonly JobRef QuarantinedId = new(Guid.Parse("00000000-0000-0000-0000-00000000000a"));

    public static readonly DateTime PendingSince = new(2026, 6, 12, 7, 30, 0, DateTimeKind.Utc);

    public FakeOutbox()
    {
        ListSources = static (query, _) =>
            Task.FromResult(new ListOutboxSourcesResponse(query.JobNamespace is null or "billing" ? [Billing] : [], null, false, 50, null));
        ListQuarantined = static (query, _) => Task.FromResult(Quarantined(query));
        Requeue = (jobNamespace, jobRefs, reason, actor, _) =>
            Control("requeue", jobNamespace, jobRefs, false, reason, actor, static (action, pendingSince) =>
                new RequeueOutboxResponse(action, pendingSince)
            );
        Discard = (jobNamespace, jobRefs, all, reason, actor, _) =>
            Control("discard", jobNamespace, jobRefs, all, reason, actor, static (action, pendingSince) =>
                new DiscardOutboxResponse(action, pendingSince)
            );
    }

    /// <summary>Accepted requeue and discard calls with their scope and audit fields; a requeue's <c>All</c> is false.</summary>
    public List<(
        string Verb,
        string JobNamespace,
        IReadOnlyList<JobRef>? JobRefs,
        bool All,
        string? Reason,
        string? Actor
    )> ControlCalls { get; } = [];

    public Func<ListOutboxSourcesQuery, CancellationToken, Task<ListOutboxSourcesResponse>> ListSources { get; set; }

    public Func<ListQuarantinedOutboxQuery, CancellationToken, Task<ListQuarantinedOutboxResponse>> ListQuarantined { get; set; }

    public Func<string, IReadOnlyList<JobRef>?, string?, string?, CancellationToken, Task<RequeueOutboxResponse>> Requeue { get; set; }

    public Func<
        string,
        IReadOnlyList<JobRef>?,
        bool,
        string?,
        string?,
        CancellationToken,
        Task<DiscardOutboxResponse>
    > Discard { get; set; }

    Task<ListOutboxSourcesResponse> IOutbox.ListSourcesAsync(ListOutboxSourcesQuery? query, CancellationToken ct) =>
        ListSources(query ?? new ListOutboxSourcesQuery(), ct);

    Task<ListQuarantinedOutboxResponse> IOutbox.ListQuarantinedAsync(ListQuarantinedOutboxQuery query, CancellationToken ct) =>
        ListQuarantined(query, ct);

    Task<RequeueOutboxResponse> IOutbox.RequeueAsync(
        string jobNamespace,
        IReadOnlyList<JobRef>? jobRefs,
        string? reasonMessage,
        CancellationToken ct
    ) => Requeue(jobNamespace, jobRefs, reasonMessage, Actor, ct);

    Task<DiscardOutboxResponse> IOutbox.DiscardAsync(
        string jobNamespace,
        IReadOnlyList<JobRef>? jobRefs,
        bool all,
        string? reasonMessage,
        CancellationToken ct
    ) => Discard(jobNamespace, jobRefs, all, reasonMessage, Actor, ct);

    private static readonly ListOutboxSourcesItem Billing = new(
        "billing",
        new JobRef(Guid.Parse("00000000-0000-0000-0000-000000000044")),
        new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc),
        5,
        1,
        IsLocal: true
    );

    private static ListQuarantinedOutboxResponse Quarantined(ListQuarantinedOutboxQuery query) =>
        query.JobNamespace == "billing"
            ? new ListQuarantinedOutboxResponse(
                [
                    new ListQuarantinedOutboxItem(
                        QuarantinedId,
                        "billing",
                        "send-invoice",
                        "inv-9",
                        "trace-9",
                        null,
                        5,
                        "route rejected: unknown job",
                        new DateTime(2026, 6, 12, 6, 0, 0, DateTimeKind.Utc)
                    ),
                ],
                null,
                false,
                50,
                query.IncludeTotal ? 1L : null
            )
            : throw new OutboxSourceNotLocalException($"Namespace '{query.JobNamespace}' has no outbox relay registered in this process.");

    private Task<T> Control<T>(
        string verb,
        string jobNamespace,
        IReadOnlyList<JobRef>? jobRefs,
        bool all,
        string? reasonMessage,
        string? actor,
        Func<ControlAction, DateTime?, T> response
    )
    {
        _ = NameSyntax.Canonicalize(jobNamespace, nameof(jobNamespace));
        if (jobNamespace == "missing")
        {
            return Task.FromResult(response(ControlAction.NotFound, null));
        }

        if (jobNamespace == "rejected")
        {
            return Task.FromResult(response(ControlAction.Rejected, PendingSince));
        }

        ControlCalls.Add((verb, jobNamespace, jobRefs, all, reasonMessage, actor));
        return Task.FromResult(response(ControlAction.Accepted, null));
    }
}
