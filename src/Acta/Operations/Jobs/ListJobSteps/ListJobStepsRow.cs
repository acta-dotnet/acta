namespace Acta;

/// <summary>Flat <c>steps</c> row for the job read surface, in SELECT order, with the ref of the job the step belongs to.</summary>
[DbProjection]
internal sealed record ListJobStepsRow(
    string Name,
    StepStatusCode Status,
    string? FailureMessage,
    DateTime CreatedAtUtc,
    DateTime ModifiedAtUtc,
    long StartedExecutionNumber,
    long? RecordedExecutionNumber,
    JobRef JobRef
)
{
    public ListJobStepsItem ToItem() =>
        new(
            Name,
            Status,
            FailureMessage,
            CreatedAtUtc,
            ModifiedAtUtc,
            StartedExecutionNumber,
            RecordedExecutionNumber,
            new StepContext(Name, JobRef, StartedExecutionNumber).IdempotencyKey
        );
}
