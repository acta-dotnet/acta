namespace Acta;

/// <summary>One step's state, with <see cref="Explanation"/> rendering it as a plain-English clause.</summary>
public sealed class ExplainJobStep
{
    /// <summary>The step's name, unique within its job.</summary>
    public string Name { get; init; }

    /// <summary>The step's status.</summary>
    public StepStatusCode Status { get; init; }

    /// <summary>The step's state in a plain-English clause.</summary>
    public string Explanation { get; init; }

    public ExplainJobStep(string Name, StepStatusCode Status, string Explanation)
    {
        this.Name = Name;
        this.Status = Status;
        this.Explanation = Explanation;
    }
}
