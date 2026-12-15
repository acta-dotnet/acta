using Xunit;

namespace Acta.Tests.Wire;

/// <summary>
/// A lane is a data name at every entry point: trimmed, lowercased, dot-separated <c>[a-z0-9][a-z0-9_-]*</c> segments
/// without trailing <c>-</c> or <c>_</c>, 1 to 128 characters, and never the reserved <c>sys</c> or under <c>sys.</c>.
/// </summary>
public sealed class LaneOptionTests
{
    public static TheoryData<string> InvalidLanes =>
        [
            "",
            "   ",
            "has space",
            "caf\u00e9",
            "order:42",
            "_order",
            "order_",
            "-order",
            "order-",
            "orders._42",
            "sys",
            "sys.reserved",
            "SYS.Reserved",
            new string('l', 129),
        ];

    [Theory]
    [InlineData("  Customer_42 ", "customer_42")]
    [InlineData("1042", "1042")]
    [InlineData("charge.1042", "charge.1042")]
    [InlineData("item.0", "item.0")]
    [InlineData("audit.job_019a4f", "audit.job_019a4f")]
    public void Builders_and_validation_accept_relaxed_data_name_lanes(string lane, string expected)
    {
        Assert.Equal(expected, new JobEnqueueOptionsBuilder().Lane(lane).Build().Lane);
        Assert.Equal(expected, JobRequestBuilder.Create("billing", "send-invoice").Lane(lane).Build().Lane);
        var request = new EnqueueJobRequest("billing", "send-invoice", Lane: lane);
        Assert.Equal(expected, JobEnqueueRequestValidation.NormalizeAndValidate(request, nameof(request)).Lane);
        Assert.Equal(expected, JobEnqueue.Prepare(request, nameof(request), int.MaxValue).Row.Lane);
    }

    [Theory]
    [InlineData(typeof(JobEnqueueOptionsBuilder))]
    [InlineData(typeof(JobRequestBuilder))]
    public void Lane_builders_name_their_parameter_lane(Type builder)
    {
        Assert.Equal("lane", Assert.Single(builder.GetMethod("Lane")!.GetParameters()).Name);
    }

    [Fact]
    public void Options_builder_canonicalizes_the_lane()
    {
        Assert.Equal("customer-42", new JobEnqueueOptionsBuilder().Lane("  Customer-42 ").Build().Lane);
    }

    [Fact]
    public void Options_builder_leaves_the_lane_unset_by_default()
    {
        Assert.Null(new JobEnqueueOptionsBuilder().Build().Lane);
    }

    [Theory]
    [MemberData(nameof(InvalidLanes))]
    public void Options_builder_rejects_an_invalid_lane(string lane)
    {
        Assert.ThrowsAny<ArgumentException>(() => new JobEnqueueOptionsBuilder().Lane(lane));
    }

    [Fact]
    public void Options_builder_rejects_a_null_lane()
    {
        Assert.Throws<ArgumentNullException>(() => new JobEnqueueOptionsBuilder().Lane(null!));
    }

    [Fact]
    public void Request_builder_canonicalizes_the_lane()
    {
        Assert.Equal("customer-42", JobRequestBuilder.Create("billing", "send-invoice").Lane("Customer-42").Build().Lane);
    }

    [Theory]
    [MemberData(nameof(InvalidLanes))]
    public void Request_builder_rejects_an_invalid_lane(string lane)
    {
        Assert.ThrowsAny<ArgumentException>(() => JobRequestBuilder.Create("billing", "send-invoice").Lane(lane));
    }

    [Fact]
    public void Request_validation_canonicalizes_the_lane()
    {
        var request = new EnqueueJobRequest("billing", "send-invoice", Lane: " Customer-42 ");

        Assert.Equal("customer-42", JobEnqueueRequestValidation.NormalizeAndValidate(request, nameof(request)).Lane);
    }

    [Theory]
    [MemberData(nameof(InvalidLanes))]
    public void Request_validation_rejects_an_invalid_lane(string lane)
    {
        var request = new EnqueueJobRequest("billing", "send-invoice", Lane: lane);

        Assert.ThrowsAny<ArgumentException>(() => JobEnqueueRequestValidation.NormalizeAndValidate(request, nameof(request)));
    }

    [Fact]
    public void Enqueue_row_carries_the_folded_lane()
    {
        var request = new EnqueueJobRequest("billing", "send-invoice", Lane: "Customer-42");

        Assert.Equal("customer-42", JobEnqueue.Prepare(request, nameof(request), int.MaxValue).Row.Lane);
    }
}
