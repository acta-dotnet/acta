using Xunit;

namespace Acta.Tests.Context;

public class SignalWaitOutcomeTests
{
    [Fact]
    public void A_raise_that_carried_a_value_answers_it_from_every_member()
    {
        var outcome = SignalWaitOutcome<string>.Signalled("approval", hasValue: true, "yes");

        Assert.True(outcome.Received);
        Assert.True(outcome.HasValue);
        Assert.Equal("yes", outcome.Value);
        Assert.True(outcome.TryGetValue(out var value));
        Assert.Equal("yes", value);
        Assert.Equal("yes", outcome.ValueOrThrow());
        outcome.ThrowIfTimedOut();
    }

    [Fact]
    public void A_raised_default_is_told_from_a_raise_without_a_value()
    {
        // A raised zero is a value; a raise without one is not, though both read as 0.
        var raisedZero = SignalWaitOutcome<int>.Signalled("count", hasValue: true, 0);
        var presenceOnly = SignalWaitOutcome<int>.Signalled("count", hasValue: false, 0);

        Assert.True(raisedZero.HasValue);
        Assert.True(raisedZero.TryGetValue(out var zero));
        Assert.Equal(0, zero);
        Assert.Equal(0, raisedZero.ValueOrThrow());
        Assert.False(presenceOnly.HasValue);
        Assert.False(presenceOnly.TryGetValue(out _));
        Assert.Equal(0, presenceOnly.Value);
        Assert.Equal("count", Assert.Throws<SignalValueMissingException>(() => presenceOnly.ValueOrThrow()).SignalName);
    }

    [Fact]
    public void ValueOrThrow_throws_SignalValueMissingException_for_a_raise_without_a_value()
    {
        // Presence-only raises carry no value: ThrowIfTimedOut and Value handle them without throwing,
        // while ValueOrThrow requires a value and throws SignalValueMissingException.
        var outcome = SignalWaitOutcome<string>.Signalled("approval", hasValue: false, null);

        Assert.True(outcome.Received);
        Assert.False(outcome.HasValue);
        Assert.False(outcome.TryGetValue(out _));
        Assert.Null(outcome.Value);
        outcome.ThrowIfTimedOut();
        var missing = Assert.Throws<SignalValueMissingException>(() => outcome.ValueOrThrow());
        Assert.Equal("approval", missing.SignalName);
        Assert.Contains("approval", missing.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_raise_that_decodes_to_null_has_no_value_and_ValueOrThrow_throws()
    {
        // A custom format can decode a raised payload to null, which holds no value.
        var outcome = SignalWaitOutcome<string>.Signalled("approval", hasValue: true, null);

        Assert.False(outcome.HasValue);
        Assert.False(outcome.TryGetValue(out _));
        Assert.Equal("approval", Assert.Throws<SignalValueMissingException>(() => outcome.ValueOrThrow()).SignalName);
    }

    [Fact]
    public void A_missing_signal_value_is_never_retried()
    {
        Assert.True(NonRetryableExceptions.IsBuiltIn(new SignalValueMissingException("approval")));
    }

    [Fact]
    public void A_timed_out_wait_has_no_value_and_both_throwing_members_throw_the_timeout()
    {
        var outcome = SignalWaitOutcome<int>.Expired("approval");

        Assert.True(outcome.TimedOut);
        Assert.False(outcome.HasValue);
        Assert.False(outcome.TryGetValue(out _));
        Assert.Equal("approval", Assert.Throws<SignalWaitTimeoutException>(() => outcome.ValueOrThrow()).SignalName);
        Assert.Equal("approval", Assert.Throws<SignalWaitTimeoutException>(outcome.ThrowIfTimedOut).SignalName);
    }
}
