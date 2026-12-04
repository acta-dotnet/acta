using Acta.Tests.AspNetCore.Fakes;
using Xunit;

namespace Acta.Tests.Jobs;

/// <summary>
/// The no-value overload of <c>IJobs.RaiseSignalAsync</c>: a token in the third slot is taken as the token, never as the
/// generic overload's value, and the signal raised carries none.
/// </summary>
public sealed class RaiseSignalOverloadTests
{
    [Fact]
    public async Task A_raise_with_no_value_carries_none_and_takes_a_token_as_a_token()
    {
        var fake = new FakeJobs();
        var raise = fake.RaiseSignal;
        var seen = new List<(JobPayload Value, CancellationToken Token)>();
        fake.RaiseSignal = (job, name, value, actor, token) =>
        {
            seen.Add((value, token));
            return raise(job, name, value, actor, token);
        };
        IJobs jobs = fake;
        using var cancellation = new CancellationTokenSource();

        await jobs.RaiseSignalAsync(FakeJobs.FoundJobRef, "approval", TestContext.Current.CancellationToken);
        await jobs.RaiseSignalAsync(FakeJobs.FoundJobRef, "approval", cancellation.Token);

        Assert.All(seen, call => Assert.True(call.Value.IsNone));
        Assert.Equal([TestContext.Current.CancellationToken, cancellation.Token], seen.Select(call => call.Token));
    }
}
