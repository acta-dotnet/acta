namespace Acta;

/// <summary>
/// One step of a job: its name, its status, the failure that ended an at-most-once step, when the step was first
/// started and last written, which executions of the job started it and recorded its outcome, and its idempotency key.
/// The step's memoized result stays the engine's.
/// </summary>
/// <param name="Name">The step's name, unique within its job.</param>
/// <param name="Status">The step's status.</param>
/// <param name="FailureMessage">Why an at-most-once step ended failed or interrupted; null for every other step.</param>
/// <param name="CreatedAtUtc">When the step first started, in UTC, in whichever execution got there first.</param>
/// <param name="ModifiedAtUtc">When the row last changed, in UTC, possibly in a later execution.</param>
/// <param name="StartedExecutionNumber">The number of the job's execution that first started the step. A later execution
/// that runs the step again keeps it.</param>
/// <param name="RecordedExecutionNumber">The number of the job's execution that recorded the step's outcome: its success, its
/// failure, or its interruption; null while the step is pending.</param>
/// <param name="IdempotencyKey">The idempotency key the step's body and check are handed, the one a provider holds the
/// step's effect under: a UUID in its dashed lowercase form, 36 characters, the same for as long as the step's row
/// stands.</param>
public sealed record ListJobStepsItem(
    string Name,
    StepStatusCode Status,
    string? FailureMessage,
    DateTime CreatedAtUtc,
    DateTime ModifiedAtUtc,
    long StartedExecutionNumber,
    long? RecordedExecutionNumber,
    string IdempotencyKey
);
