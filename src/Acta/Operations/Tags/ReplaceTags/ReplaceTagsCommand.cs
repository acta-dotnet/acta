namespace Acta;

/// <summary>The whole tag set to put on one target; an empty list clears it.</summary>
internal sealed class ReplaceTagsCommand
{
    public readonly TagTarget Target;
    public readonly IReadOnlyList<TagInput> Tags;

    public ReplaceTagsCommand(TagTarget Target, IReadOnlyList<TagInput> Tags)
    {
        this.Target = Target;
        this.Tags = Tags;
    }
}
