namespace Acta;

/// <summary>
/// Routine outcome for one <c>record_job_step</c> call; mirrors the SQL <c>outcome_code</c>.
/// </summary>
internal enum RecordJobStepOutcomeCode : byte
{
    /// <summary>Body succeeded; the step is terminal <c>Succeeded</c> with the stored result.</summary>
    Succeeded = 1,

    /// <summary>An at-most-once body failed; the step is terminal <c>Failed</c>.</summary>
    Failed = 3,

    /// <summary>
    /// Nothing was written, because this call no longer owns the step. The version CAS matched no row; or, for an
    /// ordinary step's one write, a row already holds the name or the job reset its state since the body began.
    /// </summary>
    StaleVersion = 4,
}
