using System.Text;
using Xunit;

namespace Acta.Tests.Context;

/// <summary>
/// The value on a parent's child latch is a stored protocol that SQL writes too, so its bytes are pinned, and a reader
/// takes an envelope a later version widened.
/// </summary>
public sealed class ChildOutcomeEnvelopeTests
{
    [Fact]
    public void An_envelope_is_the_status_and_the_landing_execution_when_one_is_known()
    {
        Assert.Equal(
            """{"status":220}""",
            Encoding.UTF8.GetString(ChildOutcomeEnvelope.Write(JobStatusCode.Cancelled, executionNumber: null))
        );
        Assert.Equal(
            """{"status":100,"executionNumber":3}""",
            Encoding.UTF8.GetString(ChildOutcomeEnvelope.Write(JobStatusCode.Succeeded, executionNumber: 3))
        );
    }

    [Fact]
    public void A_reader_takes_the_three_members_it_knows_and_skips_whatever_else_an_envelope_holds()
    {
        var parsed = ChildOutcomeEnvelope.Parse(
            """{"status":200,"later":{"status":100,"executionNumber":9},"executionNumber":2,"failureMessage":"card declined"}"""u8
        );

        Assert.Equal((JobStatusCode.Failed, 2L, "card declined"), parsed);
        Assert.Equal((JobStatusCode.Succeeded, null, null), ChildOutcomeEnvelope.Parse("""{"status":100}"""u8));
        Assert.Throws<InvalidOperationException>(() => ChildOutcomeEnvelope.Parse("""{"executionNumber":2}"""u8));
    }
}
