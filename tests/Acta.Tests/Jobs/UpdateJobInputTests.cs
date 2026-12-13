using Acta.Tests.Runtime;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acta.Tests.Jobs;

/// <summary>What <see cref="IJobs.UpdateInputAsync"/> refuses before it reads a row.</summary>
public sealed class UpdateJobInputTests
{
    [Fact]
    public async Task An_update_to_no_input_is_refused_before_any_read()
    {
        var jobs = ScriptedSession.Unreachable.GetRequiredService<IJobs>();
        var ct = TestContext.Current.CancellationToken;

        // A payload goes on to its write, which this session refuses.
        var payload = JobPayload.FromBytes(JobPayloadFormat.Bytes, new byte[1]);
        await Assert.ThrowsAsync<NotSupportedException>(() => jobs.UpdateInputAsync(JobLookup.ById(1), payload, ct: ct));

        var refused = await Assert.ThrowsAsync<ArgumentException>(() => jobs.UpdateInputAsync(JobLookup.ById(1), JobPayload.None, ct: ct));
        Assert.StartsWith("An input update needs a payload", refused.Message, StringComparison.Ordinal);
    }
}
