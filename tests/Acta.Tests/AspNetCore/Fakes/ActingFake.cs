namespace Acta.Tests.AspNetCore.Fakes;

/// <summary>
/// A fake whose control verbs hand their delegates the operator named through <see cref="As"/>, as the real operations
/// record the one they were asked to act as. The copy shares the original's lists and delegates, and a default delegate
/// writes to the fake that built it, so a test reads every call on the fake it holds.
/// </summary>
internal abstract class ActingFake<TSelf>
    where TSelf : ActingFake<TSelf>
{
    /// <summary>The operator this fake's control verbs report; null on the fake a test holds.</summary>
    protected string? Actor { get; private set; }

    public TSelf As(string? actor)
    {
        var acting = (TSelf)MemberwiseClone();
        acting.Actor = actor;
        return acting;
    }
}
