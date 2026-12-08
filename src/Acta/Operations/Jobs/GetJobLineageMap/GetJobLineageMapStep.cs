namespace Acta;

/// <summary>One step of the focused job, with its status explained in plain English.</summary>
public sealed class GetJobLineageMapStep
{
    /// <summary>The step's name, unique within its job.</summary>
    public string Name { get; init; }

    /// <summary>The step's status.</summary>
    public StepStatusCode Status { get; init; }

    /// <summary>The step's state in a plain-English clause.</summary>
    public string Explanation { get; init; }

    public GetJobLineageMapStep(string Name, StepStatusCode Status, string Explanation)
    {
        this.Name = Name;
        this.Status = Status;
        this.Explanation = Explanation;
    }
}
