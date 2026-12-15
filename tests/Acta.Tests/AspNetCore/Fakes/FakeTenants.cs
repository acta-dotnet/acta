namespace Acta.Tests.AspNetCore.Fakes;

/// <summary>
/// <see cref="ITenants"/> over one tenant, "cust-001" (id 1). A name that is no tenant name, such as "bad key", throws the
/// name validation error production throws, and so does "sys" on the registration and the admin verbs; "missing" reports
/// not found, and a patch with expectedVersion 999 conflicts. A registration answers already-in-state for cust-001 and
/// applied, as tenant 7, for any other name. Every other verb applies and answers the version after one change:
/// cust-001's 0, or the expected version, plus one.
/// </summary>
internal sealed class FakeTenants : ActingFake<FakeTenants>, ITenants
{
    private static readonly DateTime CreatedAtUtc = new(2026, 6, 12, 6, 0, 0, DateTimeKind.Utc);

    public FakeTenants()
    {
        Register = (tenantName, displayName, description, _) =>
        {
            NameSyntax.CanonicalizeDataName(tenantName, nameof(tenantName), NameSyntax.ExtendedMaxLength, reserveSystem: true);
            RegisterCalls.Add((tenantName, displayName, description));
            return Task.FromResult(
                tenantName == "cust-001"
                    ? new RegisterTenantResponse(1, tenantName, ControlAction.AlreadyInState)
                    : new RegisterTenantResponse(7, tenantName, ControlAction.Applied)
            );
        };
        Get = static (tenantName, _) =>
        {
            NameSyntax.CanonicalizeDataName(tenantName, nameof(tenantName), NameSyntax.ExtendedMaxLength);
            return Task.FromResult<GetTenantResponse?>(
                tenantName == "cust-001"
                    ? new GetTenantResponse(1, "cust-001", "Acme", "Acme Corp", TenantStatus.Active, CreatedAtUtc, CreatedAtUtc, 0)
                    : null
            );
        };
        List = static (_, _) =>
            Task.FromResult(
                new ListTenantsResponse(
                    [new ListTenantsItem(1, "cust-001", "Acme", "Acme Corp", TenantStatus.Active, CreatedAtUtc, CreatedAtUtc, 0)],
                    null,
                    false,
                    50,
                    null
                )
            );
        Suspend = (tenantName, reason, actor, _) =>
            Apply(tenantName, reason, actor, static (action, version) => new SuspendTenantResponse(action, version));
        Resume = (tenantName, reason, actor, _) =>
            Apply(tenantName, reason, actor, static (action, version) => new ResumeTenantResponse(action, version));
        Update = (tenantName, expectedVersion, _, _, reason, actor, _) =>
            Apply(tenantName, reason, actor, static (action, version) => new UpdateTenantResponse(action, version), expectedVersion);
    }

    public List<(string TenantName, string? DisplayName, string? Description)> RegisterCalls { get; } = [];

    public List<string?> RegisterActors { get; } = [];

    /// <summary>Applied suspend, resume, and patch calls.</summary>
    public List<(string TenantName, string? ReasonMessage, string? Actor)> SuspendResumeCalls { get; } = [];

    public Func<string, string?, string?, CancellationToken, Task<RegisterTenantResponse>> Register { get; set; }

    public Func<string, CancellationToken, Task<GetTenantResponse?>> Get { get; set; }

    public Func<ListTenantsQuery, CancellationToken, Task<ListTenantsResponse>> List { get; set; }

    public Func<string, string?, string?, CancellationToken, Task<SuspendTenantResponse>> Suspend { get; set; }

    public Func<string, string?, string?, CancellationToken, Task<ResumeTenantResponse>> Resume { get; set; }

    public Func<string, long, string?, string?, string?, string?, CancellationToken, Task<UpdateTenantResponse>> Update { get; set; }

    Task<RegisterTenantResponse> ITenants.RegisterAsync(string tenantName, string? displayName, string? description, CancellationToken ct)
    {
        RegisterActors.Add(Actor);
        return Register(tenantName, displayName, description, ct);
    }

    Task<GetTenantResponse?> ITenants.GetAsync(string tenantName, CancellationToken ct) => Get(tenantName, ct);

    Task<ListTenantsResponse> ITenants.ListAsync(ListTenantsQuery? query, CancellationToken ct) =>
        List(query ?? new ListTenantsQuery(), ct);

    Task<SuspendTenantResponse> ITenants.SuspendAsync(string tenantName, string? reasonMessage, CancellationToken ct) =>
        Suspend(tenantName, reasonMessage, Actor, ct);

    Task<ResumeTenantResponse> ITenants.ResumeAsync(string tenantName, string? reasonMessage, CancellationToken ct) =>
        Resume(tenantName, reasonMessage, Actor, ct);

    Task<UpdateTenantResponse> ITenants.UpdateAsync(
        string tenantName,
        long expectedVersion,
        string? displayName,
        string? description,
        string? reasonMessage,
        CancellationToken ct
    ) => Update(tenantName, expectedVersion, displayName, description, reasonMessage, Actor, ct);

    private Task<T> Apply<T>(
        string tenantName,
        string? reasonMessage,
        string? actor,
        Func<ControlAction, long?, T> response,
        long? expectedVersion = null
    )
    {
        _ = NameSyntax.CanonicalizeDataName(tenantName, nameof(tenantName), NameSyntax.ExtendedMaxLength, reserveSystem: true);
        if (tenantName == "missing")
        {
            return Task.FromResult(response(ControlAction.NotFound, null));
        }

        if (expectedVersion == 999)
        {
            return Task.FromResult(response(ControlAction.VersionConflict, 5));
        }

        SuspendResumeCalls.Add((tenantName, reasonMessage, actor));
        return Task.FromResult(response(ControlAction.Applied, (expectedVersion ?? 0) + 1));
    }
}
