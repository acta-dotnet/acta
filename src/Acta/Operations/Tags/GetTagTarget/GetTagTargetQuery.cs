namespace Acta;

/// <summary>The tag target to find.</summary>
internal sealed class GetTagTargetQuery
{
    public readonly TagTarget Target;

    public GetTagTargetQuery(TagTarget Target)
    {
        this.Target = Target;
    }
}
