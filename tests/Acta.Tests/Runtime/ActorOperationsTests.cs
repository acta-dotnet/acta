using Acta.Tests.AspNetCore.Fakes;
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

    // A handle keeps the object it was asked on, and each operator's is another object. The job they name is one.
    [Fact]
    public void Handles_on_one_job_are_equal_whoever_the_operator_is()
    {
        var enqueued = new JobHandle(new FakeJobs(), 42, FakeJobs.FoundJobRef, EnqueueJobAction.Inserted);
        var rebuilt = new JobHandle(new FakeJobs(), 42, FakeJobs.FoundJobRef, EnqueueJobAction.Deduplicated);

        Assert.Equal(enqueued, rebuilt);
        Assert.Equal(enqueued.GetHashCode(), rebuilt.GetHashCode());
        Assert.NotEqual(enqueued, new JobHandle(new FakeJobs(), 41, FakeJobs.MissingJobRef, EnqueueJobAction.Inserted));
        // A named ledger hands out its address, and a handle rebuilt from a bare ref is the same job's.
        var addressed = new JobHandle(new FakeJobs(), 42, new JobRef(FakeJobs.FoundJobRef.Value, "eu"), EnqueueJobAction.Inserted);
        Assert.Equal(enqueued, addressed);
        Assert.Equal(enqueued.GetHashCode(), addressed.GetHashCode());
        // A typed handle is another type, so the two compare unequal from either side.
        var typed = new JobHandle<int>(new FakeJobs(), 42, FakeJobs.FoundJobRef, EnqueueJobAction.Inserted);
        Assert.False(enqueued.Equals(typed));
        Assert.False(typed.Equals(enqueued));
    }

    [Fact]
    public void As_checks_the_name_it_is_given()
    {
        var registered = new Probe();

        // A blank name is no operator, so nothing is copied; a long one is cut; a control character is refused here.
        Assert.Same(registered, registered.As("  "));
        Assert.Equal(new string('a', 128), registered.As(new string('a', 200)).Recorded);
        Assert.Equal("actor", Assert.Throws<ArgumentException>(() => registered.As("al\u0001ice")).ParamName);
    }

    private sealed class Probe : ActorOperations<Probe>
    {
        public string? Recorded => Actor;
    }
}
