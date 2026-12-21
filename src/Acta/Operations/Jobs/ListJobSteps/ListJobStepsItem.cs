namespace Acta;

/// <summary>
/// One step of a job: its name, its status, the failure that ended an at-most-once step, when the step's row was first
/// and last written, which executions of the job started it and recorded its outcome, and its idempotency key. The
/// step's memoized result stays the engine's.
/// </summary>
public sealed class ListJobStepsItem
{
    /// <summary>The step's name, unique within its job.</summary>
    public string Name { get; init; }

    /// <summary>The step's status.</summary>
    public StepStatus Status { get; init; }

    /// <summary>Why an at-most-once step ended failed or interrupted; null for every other step.</summary>
    public string? FailureMessage { get; init; }

    /// <summary>When the step's row was written first, in UTC: at its success, or at an at-most-once step's start.</summary>
    public DateTime CreatedAtUtc { get; init; }

    /// <summary>When the row last changed, in UTC, possibly in a later execution.</summary>
    public DateTime ModifiedAtUtc { get; init; }

    /// <summary>The number of the job's execution that started an at-most-once step; a later execution keeps it. Null for an ordinary step, which is written once, when it succeeds.</summary>
    public long? StartedExecutionNumber { get; init; }

    /// <summary>The number of the job's execution that recorded the step's outcome: its success, its failure, or its interruption; null while the step is pending.</summary>
    public long? RecordedExecutionNumber { get; init; }

    /// <summary>The idempotency key the step's body is handed, the one a provider holds the step's effect under: a UUID in its dashed lowercase form, 36 characters. It is computed from the job's UUID and the step's name when the list is read, and is not stored. A key the body made with a discriminator is not listed.</summary>
    public string IdempotencyKey { get; init; }

    public ListJobStepsItem(
        string Name,
        StepStatus Status,
        string? FailureMessage,
        DateTime CreatedAtUtc,
        DateTime ModifiedAtUtc,
        long? StartedExecutionNumber,
        long? RecordedExecutionNumber,
        string IdempotencyKey
    )
    {
        this.Name = Name;
        this.Status = Status;
        this.FailureMessage = FailureMessage;
        this.CreatedAtUtc = CreatedAtUtc;
        this.ModifiedAtUtc = ModifiedAtUtc;
        this.StartedExecutionNumber = StartedExecutionNumber;
        this.RecordedExecutionNumber = RecordedExecutionNumber;
        this.IdempotencyKey = IdempotencyKey;
    }
}
