namespace Acta;

/// <summary>One tag to insert or replace on one target.</summary>
internal sealed class UpsertTagCommand
{
    public readonly TagTarget Target;
    public readonly TagInput Tag;

    public UpsertTagCommand(TagTarget Target, TagInput Tag)
    {
        this.Target = Target;
        this.Tag = Tag;
    }
}
