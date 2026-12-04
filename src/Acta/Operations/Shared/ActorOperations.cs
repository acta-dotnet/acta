namespace Acta;

/// <summary>
/// An operations class whose control verbs record an operator. The registered instance records none, and
/// <see cref="As"/> answers a copy that records one: the operator travels with the object a caller holds, so two
/// callers never share one and the container never holds one.
/// </summary>
internal abstract class ActorOperations<TSelf>
    where TSelf : ActorOperations<TSelf>
{
    /// <summary>The operator this object's control verbs record on their events; null when none is known.</summary>
    protected string? Actor { get; private set; }

    /// <summary>This object when it already records <paramref name="actor"/>, else a copy of it that does.</summary>
    internal TSelf As(string? actor)
    {
        if (actor == Actor)
        {
            return (TSelf)this;
        }

        var acting = (TSelf)MemberwiseClone();
        acting.Actor = actor;
        return acting;
    }
}
