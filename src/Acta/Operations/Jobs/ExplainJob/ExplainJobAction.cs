namespace Acta;

/// <summary>A suggested operator move.</summary>
public sealed class ExplainJobAction
{
    /// <summary>Which move it is: raise-signal, cancel, resume, restart, inspect-timeline, wait-recovery, or none. Other values may appear: keep one this client does not know.</summary>
    public string Kind { get; init; }

    /// <summary>The move, described for the operator.</summary>
    public string Description { get; init; }

    public ExplainJobAction(string Kind, string Description)
    {
        this.Kind = Kind;
        this.Description = Description;
    }
}
