namespace Acta;

/// <summary>What removing one tag did: applied, or the target did not exist.</summary>
public sealed class RemoveTagResponse : ITagMutationResponse
{
    /// <summary>What the call did: applied, or not-found.</summary>
    public ControlAction Action { get; init; }

    public RemoveTagResponse(ControlAction Action)
    {
        this.Action = Action;
    }

    long? IControlResponse.Version => null;
}
