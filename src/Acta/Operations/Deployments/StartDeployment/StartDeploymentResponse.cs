namespace Acta;

/// <summary>What a deploy decides on for each namespace it opened, read under that namespace's schedule lock.</summary>
internal readonly struct StartDeploymentResponse
{
    public readonly IReadOnlyList<StartDeploymentRow> Namespaces;

    public StartDeploymentResponse(IReadOnlyList<StartDeploymentRow> Namespaces)
    {
        this.Namespaces = Namespaces;
    }
}
