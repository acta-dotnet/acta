namespace Acta;

/// <summary>How many workers the sweep marked Dead.</summary>
internal readonly struct MarkDeadWorkersResponse
{
    public readonly int Marked;

    public MarkDeadWorkersResponse(int Marked)
    {
        this.Marked = Marked;
    }
}
