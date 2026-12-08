namespace Acta;

/// <summary>The jobs holding the refs asked for; a ref no job holds is absent.</summary>
internal sealed class ListJobsByRefResponse
{
    public IReadOnlyList<ListJobsByRefItem> Jobs { get; init; }

    public ListJobsByRefResponse(IReadOnlyList<ListJobsByRefItem> Jobs)
    {
        this.Jobs = Jobs;
    }
}
