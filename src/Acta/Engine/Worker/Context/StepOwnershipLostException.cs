namespace Acta;

/// <summary>
/// Thrown when <c>record_job_step</c> returns <c>StaleVersion</c>: while the body ran, a row took the step's name, the
/// row its start wrote changed or went, or the job's reset count moved, so the record wrote nothing. The fence refuses
/// another attempt before any of it is read, so the change is this attempt's own: the step's name ran twice at once, or
/// the handler reset the job's state while the body ran. Not a control signal: the runner fails the attempt as
/// <c>attempt-aborted</c> under the failure budget, with the step named, instead of reporting a step nothing recorded.
/// </summary>
internal sealed class StepOwnershipLostException(string stepName)
    : ActaException(
        $"Step '{stepName}' changed under its own attempt before it completed: its name ran twice at once, or the job's state was reset while its body ran."
    )
{
    public string StepName { get; } = stepName;
}
