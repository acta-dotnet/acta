namespace Acta;

/// <summary>The parent's children under the names asked for; a name no child holds is absent.</summary>
internal sealed class ListChildJobsByNameResponse
{
    public IReadOnlyList<ListChildJobsByNameItem> Children { get; init; }

    public ListChildJobsByNameResponse(IReadOnlyList<ListChildJobsByNameItem> Children)
    {
        this.Children = Children;
    }
}
