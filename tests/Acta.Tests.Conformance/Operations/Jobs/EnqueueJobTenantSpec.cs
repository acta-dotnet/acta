using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Operations.Jobs;

/// <summary>
/// Tenant resolution at enqueue: a null <c>TenantName</c> inserts <c>tenant_id = NULL</c>, a known active
/// key resolves to its id, an unknown or suspended key rejects the whole batch atomically, a child
/// inherits its parent's tenant unless it supplies its own, and the <c>ListJobs</c> tenant filter scopes
/// results to one tenant.
/// </summary>
[ConformanceSpec(
    "enqueue-jobs.tenant-scope",
    "Enqueue resolves, inherits, rejects, and filters by tenant",
    Area = "Enqueue",
    Contract = "Enqueue resolves TenantName to tenant_id, inherits it to children, rejects bad keys atomically, and gates cross-tenant children on an explicit override."
)]
[Deploys("add-numbers", "job-child-fail", "job-parent-of-tenant-named-child")]
public sealed class EnqueueJobTenantSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<EnqueueJobTenantSpec>>
{
    protected override bool RunAsWorker => true;

    private (IDbSession Db, ISqlDialect Dialect) Store() => (Db, Services.GetRequiredService<ISqlDialect>());

    private JobEnqueueValues Row(string? tenantName, long? parentId = null, string? idempotencyKey = null, bool overrideParent = false)
    {
        var serializers = Services.GetRequiredService<IJobPayloadSerializerRegistry>();
        var payload = serializers.Resolve(JobPayloadFormat.Json.Id).Serialize(new AddNumbers(1, 2));
        return new JobEnqueueValues(
            NamespaceName: TestNamespace,
            JobName: "add-numbers",
            Input: payload,
            IdempotencyKey: idempotencyKey,
            ParentJobId: parentId,
            TenantName: tenantName,
            OverrideParentTenant: overrideParent
        );
    }

    private async Task<int> CountJobsAsync(CancellationToken ct)
    {
        var namespaceId = Runtime.RegisteredNamespaceIds[TestNamespace];
        return await Db.From<JobEntity>().Where(j => j.NamespaceId == namespaceId).CountAsync(ct);
    }

    [Fact(DisplayName = "A null TenantName inserts tenant_id NULL")]
    public async Task Null_tenant_inserts_null()
    {
        var ct = TestContext.Current.CancellationToken;
        var (_, _) = Store();

        var result = (await EnqueueTestOps.EnqueueJobsAsync(Services, [Row(tenantName: null)], ct)).Jobs;
        var job = await ReadJobAsync(result[0].JobId, ct);

        Assert.NotNull(job);
        Assert.Null(job!.TenantId);
    }

    [Fact(DisplayName = "A known active TenantName resolves to its tenant id")]
    public async Task Known_tenant_resolves()
    {
        var ct = TestContext.Current.CancellationToken;
        var (_, _) = Store();
        var name = Unique("ten-known");
        var tenantId = (await Jobs.Tenants.RegisterAsync(name, null, null, ct)).TenantId;

        var result = (await EnqueueTestOps.EnqueueJobsAsync(Services, [Row(tenantName: name)], ct)).Jobs;
        var job = await ReadJobAsync(result[0].JobId, ct);

        Assert.NotNull(job);
        Assert.Equal(tenantId, job!.TenantId);
    }

    [Fact(DisplayName = "An unknown TenantName rejects the batch and persists nothing")]
    public async Task Unknown_tenant_rejects()
    {
        var ct = TestContext.Current.CancellationToken;
        var (db, dialect) = Store();
        var before = await CountJobsAsync(ct);

        await Assert.ThrowsAnyAsync<Exception>(() => EnqueueTestOps.EnqueueJobsAsync(Services, [Row(tenantName: Unique("ten-ghost"))], ct));

        Assert.Equal(before, await CountJobsAsync(ct));
    }

    [Fact(DisplayName = "A suspended TenantName rejects the batch and persists nothing")]
    public async Task Suspended_tenant_rejects()
    {
        var ct = TestContext.Current.CancellationToken;
        var (db, dialect) = Store();
        var name = Unique("ten-off");
        await Jobs.Tenants.RegisterAsync(name, null, null, ct);
        await Jobs.Tenants.SuspendAsync(name, null, ct);
        var before = await CountJobsAsync(ct);

        // A second benign row keeps this on the batch routine (single-row lists route to EnqueueJob).
        await Assert.ThrowsAnyAsync<Exception>(() =>
            EnqueueTestOps.EnqueueJobsAsync(Services, [Row(tenantName: name), Row(tenantName: null)], ct)
        );

        Assert.Equal(before, await CountJobsAsync(ct));
    }

    [Fact(DisplayName = "A batch with one bad tenant is rejected atomically (the good row never lands)")]
    public async Task Mixed_batch_rejects_atomically()
    {
        var ct = TestContext.Current.CancellationToken;
        var (db, dialect) = Store();
        var good = Unique("ten-good");
        await Jobs.Tenants.RegisterAsync(good, null, null, ct);
        var before = await CountJobsAsync(ct);

        JobEnqueueValues[] command = [Row(tenantName: good), Row(tenantName: Unique("ten-missing"))];
        await Assert.ThrowsAnyAsync<Exception>(() => EnqueueTestOps.EnqueueJobsAsync(Services, command, ct));

        Assert.Equal(before, await CountJobsAsync(ct));
    }

    [Fact(DisplayName = "A child inherits the parent's tenant when it supplies none")]
    public async Task Child_inherits_parent_tenant()
    {
        var ct = TestContext.Current.CancellationToken;
        var (_, _) = Store();
        var name = Unique("ten-parent");
        var tenantId = (await Jobs.Tenants.RegisterAsync(name, null, null, ct)).TenantId;

        var parent = (await EnqueueTestOps.EnqueueJobsAsync(Services, [Row(tenantName: name)], ct)).Jobs;
        var child = (await EnqueueTestOps.EnqueueJobsAsync(Services, [Row(tenantName: null, parentId: parent[0].JobId)], ct)).Jobs;
        var childJob = await ReadJobAsync(child[0].JobId, ct);

        Assert.NotNull(childJob);
        Assert.Equal(tenantId, childJob!.TenantId);
    }

    [Fact(DisplayName = "A child with a different TenantName and the explicit override lands under its own tenant")]
    public async Task Child_overrides_parent_tenant()
    {
        var ct = TestContext.Current.CancellationToken;
        var (_, _) = Store();
        var parentName = Unique("ten-p2");
        var childName = Unique("ten-c2");
        await Jobs.Tenants.RegisterAsync(parentName, null, null, ct);
        var childTenantId = (await Jobs.Tenants.RegisterAsync(childName, null, null, ct)).TenantId;

        var parent = (await EnqueueTestOps.EnqueueJobsAsync(Services, [Row(tenantName: parentName)], ct)).Jobs;
        var child = (
            await EnqueueTestOps.EnqueueJobsAsync(
                Services,
                [Row(tenantName: childName, parentId: parent[0].JobId, overrideParent: true)],
                ct
            )
        ).Jobs;
        var childJob = await ReadJobAsync(child[0].JobId, ct);

        Assert.NotNull(childJob);
        Assert.Equal(childTenantId, childJob!.TenantId);
    }

    [Fact(DisplayName = "A child with a different TenantName and no override is rejected atomically")]
    public async Task Child_tenant_mismatch_rejects_without_override()
    {
        var ct = TestContext.Current.CancellationToken;
        var (db, dialect) = Store();
        var parentName = Unique("ten-p3");
        var childName = Unique("ten-c3");
        await Jobs.Tenants.RegisterAsync(parentName, null, null, ct);
        await Jobs.Tenants.RegisterAsync(childName, null, null, ct);

        var parent = (await EnqueueTestOps.EnqueueJobsAsync(Services, [Row(tenantName: parentName)], ct)).Jobs;
        var before = await CountJobsAsync(ct);

        // A second benign row keeps this on the batch routine (single-row lists route to EnqueueJob)
        // and proves the whole batch rejects atomically.
        await Assert.ThrowsAnyAsync<Exception>(() =>
            EnqueueTestOps.EnqueueJobsAsync(Services, [Row(tenantName: childName, parentId: parent[0].JobId), Row(tenantName: null)], ct)
        );

        Assert.Equal(before, await CountJobsAsync(ct));
    }

    [Fact(DisplayName = "A child naming its tenant-less parent's namespace tenant explicitly lands without the override")]
    public async Task Child_key_on_tenantless_parent_needs_no_override()
    {
        var ct = TestContext.Current.CancellationToken;
        var (_, _) = Store();
        var childName = Unique("ten-c4");
        var childTenantId = (await Jobs.Tenants.RegisterAsync(childName, null, null, ct)).TenantId;

        var parent = (await EnqueueTestOps.EnqueueJobsAsync(Services, [Row(tenantName: null)], ct)).Jobs;
        var child = (await EnqueueTestOps.EnqueueJobsAsync(Services, [Row(tenantName: childName, parentId: parent[0].JobId)], ct)).Jobs;
        var childJob = await ReadJobAsync(child[0].JobId, ct);

        Assert.NotNull(childJob);
        Assert.Equal(childTenantId, childJob!.TenantId);
    }

    [Fact(
        DisplayName = "An idempotency key another tenant's job holds is refused, one row or a batch, while a side with no tenant still matches"
    )]
    public async Task A_key_another_tenants_job_holds_is_refused()
    {
        var ct = TestContext.Current.CancellationToken;
        var tenantA = Unique("ten-a");
        var tenantB = Unique("ten-b");
        await Jobs.Tenants.RegisterAsync(tenantA, null, null, ct);
        await Jobs.Tenants.RegisterAsync(tenantB, null, null, ct);
        var key = Unique("order-7");
        var payload = Services
            .GetRequiredService<IJobPayloadSerializerRegistry>()
            .Resolve(JobPayloadFormat.Json.Id)
            .Serialize(new AddNumbers(1, 2));
        EnqueueJobRequest Request(string? tenant, string idempotencyKey) =>
            new(TestNamespace, "add-numbers", payload, IdempotencyKey: idempotencyKey, TenantName: tenant);

        var held = await Jobs.EnqueueAsync(Request(tenantA, key), ct);
        Assert.Equal(EnqueueJobAction.Inserted, held.Action);
        var before = await CountJobsAsync(ct);

        var single = await Assert.ThrowsAsync<EnqueueRejectedException>(async () => await Jobs.EnqueueAsync(Request(tenantB, key), ct));
        Assert.Equal(EnqueueRejectionReason.TenantMismatch, single.Reason);
        Assert.DoesNotContain(held.JobRef.ToString(), single.Message, StringComparison.Ordinal);
        var batch = await Assert.ThrowsAsync<EnqueueRejectedException>(async () =>
            await Jobs.EnqueueJobsAsync([Request(tenantB, Unique("fresh")), Request(tenantB, key)], ct)
        );
        Assert.Equal(EnqueueRejectionReason.TenantMismatch, batch.Reason);
        Assert.Equal(before, await CountJobsAsync(ct));

        // A caller with no tenant still gets the held job, and so does any tenant for a key a job with no tenant holds.
        Assert.Equal(held.JobRef, (await Jobs.EnqueueAsync(Request(null, key), ct)).JobRef);
        var open = Unique("open-key");
        var untenanted = await Jobs.EnqueueAsync(Request(null, open), ct);
        Assert.Equal(untenanted.JobRef, (await Jobs.EnqueueAsync(Request(tenantB, open), ct)).JobRef);
    }

    [Theory(DisplayName = "A batch row whose idempotency key a job holds is answered by that job where one side has no tenant")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_batch_row_matches_a_held_key_where_one_side_has_no_tenant(bool holderHasTenant)
    {
        var ct = TestContext.Current.CancellationToken;
        var tenant = Unique("ten-key");
        await Jobs.Tenants.RegisterAsync(tenant, null, null, ct);
        var key = Unique("order-8");
        var (holder, caller) = holderHasTenant ? (tenant, (string?)null) : (null, tenant);
        var held = await EnqueueTestOps.EnqueueJobAsync(Services, Row(holder, idempotencyKey: key), ct);
        var before = await CountJobsAsync(ct);

        // The fresh row keeps this on the batch routine (single-row lists route to EnqueueJob).
        JobEnqueueValues[] rows = [Row(caller, idempotencyKey: Unique("fresh")), Row(caller, idempotencyKey: key)];
        var batch = (await EnqueueTestOps.EnqueueJobsAsync(Services, rows, ct)).Jobs;

        Assert.Equal(EnqueueJobAction.Inserted, batch[0].Action);
        Assert.Equal((EnqueueJobAction.Deduplicated, held.JobRef), (batch[1].Action, batch[1].JobRef));
        Assert.Equal(before + 1, await CountJobsAsync(ct));
    }

    [Fact(DisplayName = "ListJobs filters by tenant id")]
    public async Task ListJobs_filters_by_tenant()
    {
        var ct = TestContext.Current.CancellationToken;
        var (db, dialect) = Store();
        var name = Unique("ten-filter");
        var tenantId = (await Jobs.Tenants.RegisterAsync(name, null, null, ct)).TenantId;

        var enqueued = (await EnqueueTestOps.EnqueueJobsAsync(Services, [Row(tenantName: name)], ct)).Jobs;
        var jobId = enqueued[0].JobId;

        var matched = (await Jobs.ListAsync(new ListJobsQuery(TestNamespace, TenantId: tenantId, PageSize: 100), ct)).Items;
        Assert.Contains(matched, r => r.JobId == jobId && r.TenantId == tenantId);

        // A different (non-existent) tenant id excludes the row.
        var other = (await Jobs.ListAsync(new ListJobsQuery(TestNamespace, TenantId: tenantId + 100_000, PageSize: 100), ct)).Items;
        Assert.DoesNotContain(other, r => r.JobId == jobId);
    }

    [Fact(
        DisplayName = "A replaying parent reads the child it started before the child's tenant was suspended, and one that starts a new child is refused"
    )]
    public async Task A_replayed_child_of_a_suspended_tenant_is_answered_and_a_new_one_is_refused()
    {
        var ct = TestContext.Current.CancellationToken;
        var tenant = Unique("child-tenant");
        await Jobs.Tenants.RegisterAsync(tenant, null, null, ct);
        EnqueueJobRequest request = new(TestNamespace, "job-parent-of-tenant-named-child", JobPayload.None, TenantName: tenant);

        var parent = await Jobs.EnqueueAsync(request, ct);
        var late = await Jobs.EnqueueAsync(request, ct);
        Assert.Equal(RunOnceStatus.Suspended, await Runtime.RunOnceAsync(parent, ct));
        var child = Assert.Single(await Db.From<JobEntity>().Where(j => j.ParentJobId == parent.JobId).ToListAsync(ct));
        Assert.Equal(RunOnceStatus.Failed, await Runtime.RunOnceAsync(child.Id, ct));

        Assert.Equal(ControlAction.Applied, (await Jobs.As("op").Tenants.SuspendAsync(tenant, null, ct)).Action);

        // The replay starts the child under the same name and names its tenant: the suspended tenant refuses a new job,
        // and the one already this parent's child is answered.
        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(parent, ct));
        var outcome = await Jobs.GetResultAsync<ChildOutcomeEntry>(parent, ct);
        Assert.Equal(child.Id, outcome.ChildJobId);
        Assert.Equal(JobStatus.Failed, outcome.Status);
        Assert.Single(await Db.From<JobEntity>().Where(j => j.ParentJobId == parent.JobId).ToListAsync(ct));

        Assert.NotEqual(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(late, ct));
        Assert.Empty(await Db.From<JobEntity>().Where(j => j.ParentJobId == late.JobId).ToListAsync(ct));
    }
}
