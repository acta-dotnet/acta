using Acta.Tests.AspNetCore.Fakes;
using Xunit;

namespace Acta.Tests.Api;

/// <summary>
/// A class that implements <see cref="ISchedules"/> without the preview from an instant still compiles, as
/// <see cref="FakeSchedules"/> does, and says so when it is asked for one.
/// </summary>
public sealed class SchedulePreviewCallsTests
{
    [Fact]
    public async Task A_class_that_does_not_preview_from_an_instant_says_so()
    {
        ISchedules schedules = new FakeSchedules();
        var nightly = new ScheduleLookup("shop", "close-books", "nightly");

        var refused = await Assert.ThrowsAsync<NotSupportedException>(() =>
            schedules.PreviewFromAsync(nightly, DateTimeOffset.UtcNow, 3, TestContext.Current.CancellationToken)
        );

        Assert.StartsWith("FakeSchedules does not implement ISchedules.PreviewFromAsync:", refused.Message, StringComparison.Ordinal);
    }
}
