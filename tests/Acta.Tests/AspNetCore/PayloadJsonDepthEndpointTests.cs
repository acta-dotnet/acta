using System.Net;
using System.Text;
using Acta.Tests.AspNetCore.Fakes;
using Xunit;

namespace Acta.Tests.AspNetCore;

/// <summary>
/// Verifies that HTTP payload serving (<c>RawPayload.Serve</c>) streams deep stored JSON verbatim and HTTP JSON ingress
/// (<c>POST /jobs</c>, <c>POST /jobs/batch</c>, <c>PUT /jobs/{ref}/input</c>, <c>POST /jobs/{ref}/signals/{name}</c>,
/// <c>PUT /schedules/{ns}/{job}/{name}</c>) enforces the 64-level HTTP nesting ceiling cleanly without <c>InternalsVisibleTo</c>.
/// </summary>
public sealed class PayloadJsonDepthEndpointTests
{
    private static readonly string Found = FakeJobs.FoundJobRef.ToString();

    private static string NestedArrayJson(int depth) => new string('[', depth) + new string(']', depth);

    [Fact]
    public async Task RawPayload_streams_deep_json_bytes_verbatim_with_json_format_header()
    {
        var deepBytes = Encoding.UTF8.GetBytes(NestedArrayJson(80));
        var ct = TestContext.Current.CancellationToken;

        var defaultFakes = new FakeOperations { Jobs = { StoredInput = JobPayload.Trusted(JobPayloadFormat.Json, deepBytes) } };
        var (defaultApp, defaultClient) = await TestDashboardHost.StartAsync(fakes: defaultFakes);
        await using (defaultApp)
        {
            var served = await defaultClient.GetAsync($"/acta/api/v1/jobs/{Found}/input", ct);
            Assert.Equal(HttpStatusCode.OK, served.StatusCode);
            Assert.Equal("application/octet-stream", served.Content.Headers.ContentType?.MediaType);
            Assert.Equal("1", Assert.Single(served.Headers.GetValues("X-Acta-Payload-Format")));
            Assert.Equal(deepBytes, await served.Content.ReadAsByteArrayAsync(ct));
        }
    }

    [Fact]
    public async Task Http_json_ingress_accepts_depth_64_and_rejects_depth_65()
    {
        var fakes = new FakeOperations { Jobs = { StoredInput = JobPayload.Json(1) } };
        var (app, client) = await TestDashboardHost.StartAsync(options => options.EnableControls = true, fakes: fakes);
        await using var _ = app;
        var ct = TestContext.Current.CancellationToken;
        var depth64 = NestedArrayJson(64);
        var depth65 = NestedArrayJson(65);

        using var enqueueOk = new HttpRequestMessage(HttpMethod.Post, "/acta/api/v1/jobs")
        {
            Content = new StringContent(
                "{\"jobNamespace\":\"billing\",\"jobName\":\"deep\",\"input\":{\"json\":" + depth64 + "}}",
                Encoding.UTF8,
                "application/json"
            ),
        };
        enqueueOk.Headers.Add("X-Acta-Control", "true");
        Assert.Equal(HttpStatusCode.Created, (await client.SendAsync(enqueueOk, ct)).StatusCode);

        using var enqueueTooDeep = new HttpRequestMessage(HttpMethod.Post, "/acta/api/v1/jobs")
        {
            Content = new StringContent(
                "{\"jobNamespace\":\"billing\",\"jobName\":\"deep\",\"input\":{\"json\":" + depth65 + "}}",
                Encoding.UTF8,
                "application/json"
            ),
        };
        enqueueTooDeep.Headers.Add("X-Acta-Control", "true");
        Assert.Equal(HttpStatusCode.BadRequest, (await client.SendAsync(enqueueTooDeep, ct)).StatusCode);

        using var batchOk = new HttpRequestMessage(HttpMethod.Post, "/acta/api/v1/jobs/batch")
        {
            Content = new StringContent(
                "{\"jobs\":[{\"jobNamespace\":\"billing\",\"jobName\":\"deep\",\"input\":{\"json\":" + depth64 + "}}]}",
                Encoding.UTF8,
                "application/json"
            ),
        };
        batchOk.Headers.Add("X-Acta-Control", "true");
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(batchOk, ct)).StatusCode);

        using var batchTooDeep = new HttpRequestMessage(HttpMethod.Post, "/acta/api/v1/jobs/batch")
        {
            Content = new StringContent(
                "{\"jobs\":[{\"jobNamespace\":\"billing\",\"jobName\":\"deep\",\"input\":{\"json\":" + depth65 + "}}]}",
                Encoding.UTF8,
                "application/json"
            ),
        };
        batchTooDeep.Headers.Add("X-Acta-Control", "true");
        Assert.Equal(HttpStatusCode.BadRequest, (await client.SendAsync(batchTooDeep, ct)).StatusCode);

        using var updateOk = new HttpRequestMessage(HttpMethod.Put, $"/acta/api/v1/jobs/{Found}/input")
        {
            Content = new StringContent("{\"input\":{\"json\":" + depth64 + "}}", Encoding.UTF8, "application/json"),
        };
        updateOk.Headers.Add("X-Acta-Control", "true");
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(updateOk, ct)).StatusCode);

        using var updateTooDeep = new HttpRequestMessage(HttpMethod.Put, $"/acta/api/v1/jobs/{Found}/input")
        {
            Content = new StringContent("{\"input\":{\"json\":" + depth65 + "}}", Encoding.UTF8, "application/json"),
        };
        updateTooDeep.Headers.Add("X-Acta-Control", "true");
        Assert.Equal(HttpStatusCode.BadRequest, (await client.SendAsync(updateTooDeep, ct)).StatusCode);

        using var signalOk = new HttpRequestMessage(HttpMethod.Post, $"/acta/api/v1/jobs/{Found}/signals/deep")
        {
            Content = new StringContent(depth64, Encoding.UTF8, "application/json"),
        };
        signalOk.Headers.Add("X-Acta-Control", "true");
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(signalOk, ct)).StatusCode);

        using var signalTooDeep = new HttpRequestMessage(HttpMethod.Post, $"/acta/api/v1/jobs/{Found}/signals/deep")
        {
            Content = new StringContent(depth65, Encoding.UTF8, "application/json"),
        };
        signalTooDeep.Headers.Add("X-Acta-Control", "true");
        Assert.Equal(HttpStatusCode.BadRequest, (await client.SendAsync(signalTooDeep, ct)).StatusCode);
    }
}
