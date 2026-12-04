using Xunit;

namespace Acta.Tests.Runtime;

/// <summary>
/// <see cref="ActorOperations{TSelf}.As"/>: the answer records the operator, and the object it was asked on keeps its
/// own. The conformance actor specs pin the same on each provider's events.
/// </summary>
public sealed class ActorOperationsTests
{
    [Fact]
    public void As_answers_a_copy_and_leaves_the_object_it_was_asked_on()
    {
        var registered = new Probe();

        var alice = registered.As("alice");
        var bob = alice.As("bob");

        Assert.Null(registered.Recorded);
        Assert.Equal("alice", alice.Recorded);
        Assert.Equal("bob", bob.Recorded);
        Assert.Null(bob.As(null).Recorded);
    }

    // A group door asks on every access, so an object that already records the operator answers itself.
    [Fact]
    public void As_with_the_operator_already_recorded_answers_the_same_object()
    {
        var registered = new Probe();
        var alice = registered.As("alice");

        Assert.Same(registered, registered.As(null));
        Assert.Same(alice, alice.As("alice"));
    }

    private sealed class Probe : ActorOperations<Probe>
    {
        public string? Recorded => Actor;
    }
}
