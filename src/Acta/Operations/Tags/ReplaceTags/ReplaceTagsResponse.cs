namespace Acta;

/// <summary>What replacing a target's tags did: applied, or the target did not exist.</summary>
public sealed class ReplaceTagsResponse : ITagMutationResponse
{
    public ControlAction Action { get; init; }

    public ReplaceTagsResponse(ControlAction Action)
    {
        this.Action = Action;
    }

    long? IControlResponse.Version => null;
}
