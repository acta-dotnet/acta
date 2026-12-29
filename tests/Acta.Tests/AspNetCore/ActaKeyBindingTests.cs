using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace Acta.Tests.AspNetCore;

/// <summary>
/// ASP.NET Core binds a parameter of a type that has a <c>TryParse</c> by calling it, so an endpoint takes an
/// <see cref="ActaKey"/> from a header, the route or the query as it is, and a text that is no key answers 400.
/// </summary>
public sealed class ActaKeyBindingTests
{
    [Fact]
    public async Task An_endpoint_takes_a_key_from_a_header_and_answers_400_for_a_text_that_is_none()
    {
        var (app, client) = await TestDashboardHost.StartAsync(configureApp: app =>
            app.MapPost("/orders", ([FromHeader(Name = "Idempotency-Key")] ActaKey key) => key.ToString())
        );
        await using var _ = app;
        var ct = TestContext.Current.CancellationToken;

        var taken = await PostAsync(client, " process-order:1042 ", ct);
        var reserved = await PostAsync(client, "sys.retention", ct);
        var missing = await PostAsync(client, null, ct);

        Assert.Equal(HttpStatusCode.OK, taken.StatusCode);
        Assert.Equal("process-order:1042", await taken.Content.ReadAsStringAsync(ct));
        Assert.Equal(HttpStatusCode.BadRequest, reserved.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string? key, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/orders");
        if (key is not null)
        {
            request.Headers.TryAddWithoutValidation("Idempotency-Key", key);
        }

        return await client.SendAsync(request, ct);
    }
}
