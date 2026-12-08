namespace Acta;

/// <summary>What upserting one tag did: applied, or the target did not exist.</summary>
public sealed class UpsertTagResponse : ITagMutationResponse
{
    /// <summary>What the call did: applied, or not-found.</summary>
    public ControlAction Action { get; init; }

    public UpsertTagResponse(ControlAction Action)
    {
        this.Action = Action;
    }

    long? IControlResponse.Version => null;
}
