namespace Acta;

/// <summary>
/// An operations class whose control verbs record an operator. The registered instance records none, and
/// <see cref="As"/> answers a copy that records one: each caller holds its own operator, so two callers never share
/// one and the container never holds one.
/// </summary>
internal abstract class ActorOperations<TSelf>
    where TSelf : ActorOperations<TSelf>
{
    /// <summary>The operator this object's control verbs record on their events; null when none is known.</summary>
    protected string? Actor { get; private set; }

    /// <summary>
    /// This object when it already records <paramref name="actor"/>, else a copy of it that does. The name is cut and
    /// checked here, so a refusal comes from the call that gave it; a blank one records none.
    /// </summary>
    internal TSelf As(string? actor)
    {
        var name = JobControlActor.Operator(actor);
        if (name == Actor)
        {
            return (TSelf)this;
        }

        var acting = (TSelf)MemberwiseClone();
        acting.Actor = name;
        return acting;
    }
}
