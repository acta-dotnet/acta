namespace Acta;

/// <summary>One sequence in a page.</summary>
public sealed class ListSequencesItem
{
    /// <summary>The sequence's name, in lowercase as it is stored.</summary>
    public string Name { get; init; }

    /// <summary>Where the sequence stands: the last number it has given out, or the floor it was stored at.</summary>
    public long Current { get; init; }

    public ListSequencesItem(string Name, long Current)
    {
        this.Name = Name;
        this.Current = Current;
    }
}
