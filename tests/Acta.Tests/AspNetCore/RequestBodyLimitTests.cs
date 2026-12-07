using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Acta.AspNetCore;
using Acta.Tests.AspNetCore.Fakes;
using Acta.Tests.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acta.Tests.AspNetCore;

/// <summary>
/// The aggregate request-body ceiling (<see cref="JobsAdvancedOptions.MaxInlinePayloadBytes"/>):
/// a declared over-limit length rejects before the body is read, a chunked body without a declared
/// length trips the counting stream mid-read, and both surface as 413 without reaching the store.
/// </summary>
public sealed class RequestBodyLimitTests
{
    private static Task<(Microsoft.AspNetCore.Builder.WebApplication App, HttpClient Client)> StartAsync(FakeOperations fakes) =>
        TestDashboardHost.StartAsync(
            configureDashboard: o => o.EnableControls = true,
            configureBuilder: b => b.Services.Configure<JobsOptions>(o => o.Advanced.MaxInlinePayloadBytes = 64),
            fakes: fakes
        );

    private static HttpRequestMessage Pause(string body, bool declaredLength)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/acta/api/v1/jobs/{FakeJobs.FoundJobRef}/pause")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        if (!declaredLength)
        {
            request.Content.Headers.ContentLength = null;
        }

        request.Headers.Add("X-Acta-Control", "true");
        return request;
    }

    private static string Body(int reasonLength) => $$"""{"reasonMessage":"{{new string('a', reasonLength)}}"}""";

    [Fact]
    public async Task Declared_over_limit_body_maps_to_413_without_reaching_jobs()
    {
        var fakes = new FakeOperations();
        var (app, client) = await StartAsync(fakes);
        await using var _ = app;

        var response = await client.SendAsync(Pause(Body(200), declaredLength: true), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Empty(fakes.Jobs.ControlCalls);
    }

    [Fact]
    public async Task Chunked_over_limit_body_maps_to_413_without_reaching_jobs()
    {
        var fakes = new FakeOperations();
        var (app, client) = await StartAsync(fakes);
        await using var _ = app;

        var response = await client.SendAsync(Pause(Body(200), declaredLength: false), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Empty(fakes.Jobs.ControlCalls);
    }

    [Fact]
    public async Task Body_within_the_limit_still_reaches_the_control()
    {
        var fakes = new FakeOperations();
        var (app, client) = await StartAsync(fakes);
        await using var _ = app;

        var response = await client.SendAsync(Pause(Body(10), declaredLength: true), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Single(fakes.Jobs.ControlCalls);
    }

    /// <summary>
    /// The body readers have no cap of their own: every route of the API is sent a chunked JSON body past the ceiling, and
    /// each one that reads from it answers the 413 the ceiling's bounded stream raises, whatever its method. AcceptsJson
    /// attaches the ceiling with the body's declaration, so a route that reads a body it does not declare fails here.
    /// </summary>
    [Fact]
    public async Task Every_route_that_reads_its_body_reads_it_behind_the_ceiling()
    {
        var read = false;
        var (app, client) = await TestDashboardHost.StartAsync(
            configureDashboard: o => o.EnableControls = true,
            configureBuilder: b => b.Services.Configure<JobsOptions>(o => o.Advanced.MaxInlinePayloadBytes = 64),
            configureApp: app =>
                app.Use(
                    (http, next) =>
                    {
                        http.Request.Body = new ReadProbe(http.Request.Body, () => read = true);
                        return next(http);
                    }
                )
        );
        await using var _ = app;

        var unbounded = new List<string>();
        var readers = 0;
        foreach (var endpoint in app.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>())
        {
            if (endpoint.RoutePattern.RawText is not { } pattern || !pattern.StartsWith("/acta/api/v1/", StringComparison.Ordinal))
            {
                continue;
            }

            var url = endpoint.RoutePattern.Parameters.Aggregate(pattern, (filled, parameter) =>
                filled.Replace(
                    $"{{{parameter.Name}}}",
                    Uri.EscapeDataString(OpenApiExamples.RouteValues[parameter.Name]),
                    StringComparison.Ordinal
                )
            );
            var query = string.Join(
                '&',
                endpoint
                    .Metadata.OfType<QueryParameterDoc>()
                    .Where(doc => doc.Required)
                    .Select(doc => $"{doc.Name}={Uri.EscapeDataString(OpenApiExamples.RouteValues[doc.Name])}")
            );
            foreach (var method in endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? [])
            {
                read = false;
                var content = TestDashboardHost.UndeclaredContent(Body(200));
                content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                using var request = new HttpRequestMessage(new HttpMethod(method), query.Length == 0 ? url : $"{url}?{query}")
                {
                    Content = content,
                };
                request.Headers.Add("X-Acta-Control", "true");
                using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
                if (read)
                {
                    readers++;
                    if (response.StatusCode != HttpStatusCode.RequestEntityTooLarge)
                    {
                        unbounded.Add($"{method} {pattern}: read the body and answered {(int)response.StatusCode}.");
                    }
                }
            }
        }

        Assert.True(readers > 30, $"only {readers} routes read a body; the walk is broken.");
        Assert.True(unbounded.Count == 0, "Routes read a body past the ceiling:\n" + string.Join('\n', unbounded));
    }

    // Reports every read of the request body to the test, under whatever the route wraps around it.
    private sealed class ReadProbe(Stream inner, Action onRead) : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            onRead();
            return inner.Read(buffer, offset, count);
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            onRead();
            return inner.ReadAsync(buffer, cancellationToken);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Flush() { }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
