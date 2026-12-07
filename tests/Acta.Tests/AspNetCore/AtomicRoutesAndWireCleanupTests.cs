using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Acta.Tests.AspNetCore.Fakes;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acta.Tests.AspNetCore;

/// <summary>
/// Verifies the atomic job endpoints (<c>/explain</c>, <c>/lineage</c>, <c>/status</c>, <c>POST /jobs/batch</c>) and
/// wire cleanups (empty-body tag upserts, <c>AsOperator</c> propagation, <c>NextRunAtUtc</c> normalization, and
/// single-lookup input updates).
/// </summary>
public sealed class AtomicRoutesAndWireCleanupTests
{
    private const string Confirm = "X-Acta-Control";
    private static readonly string Found = FakeJobs.FoundJobRef.ToString();
    private static readonly string Missing = FakeJobs.MissingJobRef.ToString();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Explain_endpoint_returns_explanation_or_404()
    {
        var (app, client) = await TestDashboardHost.StartAsync();
        await using var _ = app;

        var ok = await client.GetAsync($"/acta/api/v1/jobs/{Found}/explain", Ct);
        var notFound = await client.GetAsync($"/acta/api/v1/jobs/{Missing}/explain", Ct);
        var bad = await client.GetAsync("/acta/api/v1/jobs/not-a-ref/explain", Ct);

        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        var node = JsonNode.Parse(await ok.Content.ReadAsStringAsync(Ct))!;
        Assert.Equal(Found, node["jobRef"]!.GetValue<string>());
        Assert.Equal("ready", node["status"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.NotFound, notFound.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
    }

    [Fact]
    public async Task Lineage_endpoint_passes_childLimit_and_rejects_non_positive()
    {
        int? observedLimit = null;
        var fakes = new FakeOperations();
        var inner = fakes.Jobs.GetLineageMap;
        fakes.Jobs.GetLineageMap = (job, options, ct) =>
        {
            observedLimit = options?.ChildLimit;
            return inner(job, options, ct);
        };
        var (app, client) = await TestDashboardHost.StartAsync(fakes: fakes);
        await using var _ = app;

        var ok = await client.GetAsync($"/acta/api/v1/jobs/{Found}/lineage?childLimit=25", Ct);
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Equal(25, observedLimit);
        var node = JsonNode.Parse(await ok.Content.ReadAsStringAsync(Ct))!;
        Assert.Equal(Found, node["job"]!["jobRef"]!.GetValue<string>());

        var bad = await client.GetAsync($"/acta/api/v1/jobs/{Found}/lineage?childLimit=0", Ct);
        var notFound = await client.GetAsync($"/acta/api/v1/jobs/{Missing}/lineage", Ct);
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, notFound.StatusCode);
    }

    [Fact]
    public async Task Status_endpoint_returns_status_or_404()
    {
        var (app, client) = await TestDashboardHost.StartAsync();
        await using var _ = app;

        var ok = await client.GetAsync($"/acta/api/v1/jobs/{Found}/status", Ct);
        var notFound = await client.GetAsync($"/acta/api/v1/jobs/{Missing}/status", Ct);

        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Equal("""{"status":"ready"}""", await ok.Content.ReadAsStringAsync(Ct));
        Assert.Equal(HttpStatusCode.NotFound, notFound.StatusCode);
    }

    [Fact]
    public async Task Batch_enqueue_validates_items_normalizes_instants_and_propagates_operator()
    {
        var fakes = new FakeOperations();
        var (app, client) = await TestDashboardHost.StartAuthenticatedAsync(
            principalName: "alice",
            configureDashboard: o => o.EnableControls = true,
            fakes: fakes
        );
        await using var _ = app;

        using var okRequest = new HttpRequestMessage(HttpMethod.Post, "/acta/api/v1/jobs/batch")
        {
            Content = new StringContent(
                """{"jobs":[{"jobNamespace":"billing","jobName":"send-invoice","nextRunAtUtc":"2030-05-01T12:00:00","tenantName":"cust-001"},{"jobNamespace":"billing","jobName":"send-invoice","idempotencyKey":"k-2"}]}""",
                Encoding.UTF8,
                "application/json"
            ),
        };
        var ok = await client.SendAsync(okRequest, Ct);
        var body = JsonNode.Parse(await ok.Content.ReadAsStringAsync(Ct))!;

        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Equal(2, body["jobs"]!.AsArray().Count);
        Assert.Equal("alice", Assert.Single(fakes.Jobs.EnqueueActors));
        Assert.Equal(2, fakes.Jobs.EnqueueRequests.Count);
        Assert.Equal(DateTimeKind.Utc, fakes.Jobs.EnqueueRequests[0].NextRunAtUtc!.Value.Kind);
        Assert.Equal("cust-001", fakes.Jobs.EnqueueRequests[0].TenantName);

        using var emptyRequest = new HttpRequestMessage(HttpMethod.Post, "/acta/api/v1/jobs/batch")
        {
            Content = new StringContent("""{"jobs":[]}""", Encoding.UTF8, "application/json"),
        };
        Assert.Equal(HttpStatusCode.BadRequest, (await client.SendAsync(emptyRequest, Ct)).StatusCode);

        using var badItemRequest = new HttpRequestMessage(HttpMethod.Post, "/acta/api/v1/jobs/batch")
        {
            Content = new StringContent("""{"jobs":[{"jobNamespace":"billing"}]}""", Encoding.UTF8, "application/json"),
        };
        Assert.Equal(HttpStatusCode.BadRequest, (await client.SendAsync(badItemRequest, Ct)).StatusCode);
    }

    [Fact]
    public async Task Batch_enqueue_enforces_body_ceiling_and_maps_rejection_to_409()
    {
        var fakes = new FakeOperations();
        fakes.Jobs.EnqueueJobs = (_, _) => throw new EnqueueRejectedException(EnqueueRejectionReason.TenantSuspended, "Tenant suspended.");
        var (app, client) = await TestDashboardHost.StartAsync(
            configureDashboard: o => o.EnableControls = true,
            configureBuilder: b => b.Services.Configure<JobsOptions>(o => o.Advanced.MaxInlinePayloadBytes = 256),
            fakes: fakes
        );
        await using var _ = app;

        using var rejected = new HttpRequestMessage(HttpMethod.Post, "/acta/api/v1/jobs/batch")
        {
            Content = new StringContent("""{"jobs":[{"jobNamespace":"billing","jobName":"a"}]}""", Encoding.UTF8, "application/json"),
        };
        var conflict = await client.SendAsync(rejected, Ct);
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);

        using var oversized = new HttpRequestMessage(HttpMethod.Post, "/acta/api/v1/jobs/batch")
        {
            Content = new StringContent(
                $$$"""{"jobs":[{"jobNamespace":"billing","jobName":"a","input":{"json":"{{{new string('x', 512)}}}"}}]}""",
                Encoding.UTF8,
                "application/json"
            ),
        };
        var tooLarge = await client.SendAsync(oversized, Ct);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, tooLarge.StatusCode);
    }

    [Fact]
    public async Task Batch_enqueue_maps_duplicate_idempotency_key_in_batch_to_400()
    {
        var fakes = new FakeOperations();
        var duplicate = DuplicateIdempotencyKeyInBatchException.ForRoot("billing", "inv-1", 0, 1);
        fakes.Jobs.EnqueueJobs = (_, _) => throw duplicate;
        var (app, client) = await TestDashboardHost.StartAsync(configureDashboard: o => o.EnableControls = true, fakes: fakes);
        await using var _ = app;

        using var request = new HttpRequestMessage(HttpMethod.Post, "/acta/api/v1/jobs/batch")
        {
            Content = new StringContent(
                """{"jobs":[{"jobNamespace":"billing","jobName":"a","idempotencyKey":"inv-1"},{"jobNamespace":"billing","jobName":"a","idempotencyKey":"inv-1"}]}""",
                Encoding.UTF8,
                "application/json"
            ),
        };
        var response = await client.SendAsync(request, Ct);
        var problem = JsonNode.Parse(await response.Content.ReadAsStringAsync(Ct))!;

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("Invalid request.", problem["title"]!.GetValue<string>());
        Assert.Equal(duplicate.Message, problem["detail"]!.GetValue<string>());
    }

    [Fact]
    public async Task Single_enqueue_normalizes_NextRunAtUtc_and_records_authenticated_operator()
    {
        var fakes = new FakeOperations();
        var (app, client) = await TestDashboardHost.StartAuthenticatedAsync(
            principalName: "bob",
            configureDashboard: o => o.EnableControls = true,
            fakes: fakes
        );
        await using var _ = app;

        using var request = new HttpRequestMessage(HttpMethod.Post, "/acta/api/v1/jobs")
        {
            Content = new StringContent(
                """{"jobNamespace":"billing","jobName":"send-invoice","nextRunAtUtc":"2030-05-01T12:00:00"}""",
                Encoding.UTF8,
                "application/json"
            ),
        };
        var response = await client.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal("bob", Assert.Single(fakes.Jobs.EnqueueActors));
        var recorded = Assert.Single(fakes.Jobs.EnqueueRequests);
        Assert.Equal(DateTimeKind.Utc, recorded.NextRunAtUtc!.Value.Kind);
    }

    [Fact]
    public async Task Register_tenant_and_tag_mutations_record_authenticated_operator_and_empty_tag_body_upserts_presence_tag()
    {
        var fakes = new FakeOperations();
        var (app, client) = await TestDashboardHost.StartAuthenticatedAsync(
            principalName: "carol",
            configureDashboard: o => o.EnableControls = true,
            fakes: fakes
        );
        await using var _ = app;

        using var tenantReq = new HttpRequestMessage(HttpMethod.Post, "/acta/api/v1/tenants")
        {
            Content = JsonContent.Create(new { tenantName = "cust-009" }),
        };
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(tenantReq, Ct)).StatusCode);
        Assert.Equal("carol", Assert.Single(fakes.Tenants.RegisterActors));

        // Empty-body PUT creates a presence-only tag without requiring {"value":null}.
        using var tagPut = new HttpRequestMessage(HttpMethod.Put, $"/acta/api/v1/jobs/{Found}/tags/vip");
        tagPut.Headers.Add(Confirm, "true");
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(tagPut, Ct)).StatusCode);
        var upserted = Assert.Single(fakes.Tags.UpsertCalls);
        Assert.Equal("vip", upserted.Name);
        Assert.Null(upserted.Value);

        using var tagDelete = new HttpRequestMessage(HttpMethod.Delete, $"/acta/api/v1/jobs/{Found}/tags/vip");
        tagDelete.Headers.Add(Confirm, "true");
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(tagDelete, Ct)).StatusCode);
        Assert.Equal(["carol", "carol"], fakes.Tags.MutationActors);
    }

    [Fact]
    public async Task Update_job_input_passes_resolved_job_id_instead_of_looking_up_ref_twice()
    {
        var fakes = new FakeOperations
        {
            Jobs = { StoredInput = JobPayload.FromBytes(JobPayloadFormat.Json, Encoding.UTF8.GetBytes("{}")) },
        };
        JobLookup? seenLookup = null;
        var inner = fakes.Jobs.UpdateInput;
        fakes.Jobs.UpdateInput = (job, input, reason, actor, ct) =>
        {
            seenLookup = job;
            return inner(job, input, reason, actor, ct);
        };
        var (app, client) = await TestDashboardHost.StartAsync(configureDashboard: o => o.EnableControls = true, fakes: fakes);
        await using var _ = app;

        using var request = new HttpRequestMessage(HttpMethod.Put, $"/acta/api/v1/jobs/{Found}/input")
        {
            Content = new StringContent("""{"input":{"json":{"ok":true}}}""", Encoding.UTF8, "application/json"),
        };
        var response = await client.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(JobLookupKind.JobId, seenLookup?.Kind);
        Assert.Equal(42, seenLookup?.JobId);
    }
}
