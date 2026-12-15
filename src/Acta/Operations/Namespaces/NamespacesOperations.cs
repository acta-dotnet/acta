namespace Acta;

/// <summary><see cref="INamespaces"/>, one line per operation.</summary>
internal sealed class NamespacesOperations(
    GetNamespaceHandler getNamespace,
    ListNamespacesHandler listNamespaces,
    SuspendNamespaceHandler suspendNamespace,
    ResumeNamespaceHandler resumeNamespace,
    UpdateNamespaceHandler updateNamespace
) : ActorOperations<NamespacesOperations>, INamespaces
{
    public Task<GetNamespaceResponse?> GetAsync(string jobNamespace, CancellationToken ct = default) =>
        getNamespace.HandleAsync(new GetNamespaceQuery(jobNamespace), ct);

    public Task<ListNamespacesResponse> ListAsync(ListNamespacesQuery? query = null, CancellationToken ct = default) =>
        listNamespaces.HandleAsync(query ?? new ListNamespacesQuery(), ct);

    public Task<SuspendNamespaceResponse> SuspendAsync(string jobNamespace, string? reasonMessage = null, CancellationToken ct = default) =>
        suspendNamespace.HandleAsync(new SuspendNamespaceCommand(jobNamespace, reasonMessage, Actor), ct);

    public Task<ResumeNamespaceResponse> ResumeAsync(string jobNamespace, string? reasonMessage = null, CancellationToken ct = default) =>
        resumeNamespace.HandleAsync(new ResumeNamespaceCommand(jobNamespace, reasonMessage, Actor), ct);

    public Task<UpdateNamespaceResponse> UpdateAsync(
        string jobNamespace,
        long expectedVersion,
        string? ownerTeam,
        string? description,
        string? reasonMessage = null,
        CancellationToken ct = default
    ) =>
        updateNamespace.HandleAsync(
            new UpdateNamespaceCommand(jobNamespace, expectedVersion, ownerTeam, description, reasonMessage, Actor),
            ct
        );
}
