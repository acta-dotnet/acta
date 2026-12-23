using Acta.AspNetCore;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Xunit;

namespace Acta.Tests.AspNetCore;

/// <summary>
/// What of a request's target is sent on to another ledger, read on a bare context: a server refuses a bare <c>#</c>
/// itself, so <see cref="LedgerForwardingTests"/> cannot bring one to the sender.
/// </summary>
public sealed class LedgerTargetTests
{
    [Theory]
    [InlineData("/acta/api/v1/definitions/ledger-forward/a#b/events", "/acta/api/v1/definitions/ledger-forward/a#b/events", "", null)]
    [InlineData("/acta/api/v1/jobs?jobName=a#b", "/acta/api/v1/jobs", "?jobName=a#b", null)]
    [InlineData("http://home#us/acta/api/v1/jobs", "/acta/api/v1/jobs", "", null)]
    // The server kept no target as written, so the target is built from the query it read, which escapes the mark.
    [InlineData("", "/acta/api/v1/jobs", "?jobName=a#b", "/v1/jobs?jobName=a%23b")]
    public void A_fragment_mark_as_written_is_never_sent_on(string rawTarget, string path, string query, string? below)
    {
        var http = new DefaultHttpContext();
        http.Features.GetRequiredFeature<IHttpRequestFeature>().RawTarget = rawTarget;
        http.Request.Path = path;
        http.Request.QueryString = new QueryString(query);
        http.SetEndpoint(new RouteEndpoint(_ => Task.CompletedTask, RoutePatternFactory.Parse("/acta/api/v1/{**rest}"), 0, null, null));

        Assert.Equal(below, LedgerSender.Target(http)?.Below);
    }
}
