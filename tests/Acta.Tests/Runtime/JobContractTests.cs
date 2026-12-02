using Xunit;

namespace Acta.Tests.Runtime;

public sealed class JobContractTests
{
    [Fact]
    public void Carries_the_route_its_call_enqueues_by()
    {
        var c = new JobContract("shop", "echo", JobPayloadFormat.Json);
        Assert.Equal(new JobRoute("shop", "echo", JobPayloadFormat.Json), c.Route);
    }

    [Fact]
    public void ToString_is_namespace_slash_job()
    {
        var c = new JobContract("shop", "echo", JobPayloadFormat.Json);
        Assert.Equal("shop/echo", c.ToString());
    }
}
