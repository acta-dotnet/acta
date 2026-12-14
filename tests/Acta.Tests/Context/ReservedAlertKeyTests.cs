using Xunit;

namespace Acta.Tests.Context;

/// <summary>
/// <c>AlertAsync</c> and <c>ResolveAlertAsync</c> refuse the keys Acta's own alerts hold, and <c>AlertAsync</c> refuses a
/// severity that is not a specified one; the internal resolve path Acta's own jobs use does not refuse the key.
/// </summary>
public sealed class ReservedAlertKeyTests
{
    [Theory]
    [InlineData("sys.outbox.quarantine")]
    [InlineData("auto:anything")]
    [InlineData("  sys.padded  ")]
    public async Task A_reserved_key_is_refused_on_both_public_methods(string key)
    {
        var ctx = new RecordingJobContext();

        await Assert.ThrowsAsync<ArgumentException>(() => ctx.AlertAsync("Title", "Message", deduplicationKey: key));
        await Assert.ThrowsAsync<ArgumentException>(() => ctx.ResolveAlertAsync(key));
        Assert.Empty(ctx.Alerts);
    }

    [Theory]
    [InlineData("system.report")]
    [InlineData("auto-report")]
    [InlineData("SYS.upper")]
    public async Task An_ordinary_key_is_not_refused(string key)
    {
        var ctx = new RecordingJobContext();

        await ctx.AlertAsync("Title", "Message", deduplicationKey: key);

        Assert.Equal(key, Assert.Single(ctx.Alerts).DeduplicationKey);
        // The double has no resolve sink, so reaching it proves the key got past the refusal.
        await Assert.ThrowsAsync<NotSupportedException>(() => ctx.ResolveAlertAsync(key));
    }

    [Fact]
    public async Task Acta_own_resolve_path_reaches_the_sink_for_a_reserved_key()
    {
        var ctx = new RecordingJobContext();

        await Assert.ThrowsAsync<NotSupportedException>(() => ctx.ResolveAlertConditionAsync("sys.outbox.quarantine"));
    }

    [Theory]
    [InlineData(AlertSeverityCode.Unspecified)]
    [InlineData((AlertSeverityCode)42)]
    public async Task A_severity_that_is_not_specified_is_refused(AlertSeverityCode severity)
    {
        var ctx = new RecordingJobContext();

        await Assert.ThrowsAsync<ArgumentException>(() => ctx.AlertAsync("Title", "Message", severity));
        Assert.Empty(ctx.Alerts);
    }
}
