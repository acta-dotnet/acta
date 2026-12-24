using System.Text.Json.Serialization;

namespace Acta;

/// <summary>
/// Where a step stands. An ordinary step is stored once, succeeded, unless its call stores its start. A step with a stored
/// start is pending from it until it succeeds; an at-most-once one ends failed when its body threw, an unknown outcome aside,
/// or was refused before it ran, or interrupted when it was re-entered before it completed.
/// </summary>
[JsonConverter(typeof(StepStatusJsonConverter))]
[CodeKind("step-status")]
public enum StepStatus : byte
{
    [Code("unspecified", "Step status not recognized by this build; the row was written by a newer Acta.")]
    Unspecified = 0,

    /// <summary>A step whose start is stored (at-most-once, or <c>recordStart</c>), with no outcome recorded.
    /// <c>Result</c> is NULL. Any other step has no row until it succeeds.</summary>
    [Code(
        "pending",
        "A step whose start is stored has started, with no outcome recorded. An attempt lost here leaves an at-most-once step interrupted; any other runs again."
    )]
    Pending = 10,

    /// <summary>Terminal success. <c>Result</c> carries the encoded payload (or <c>ResultFormatId = 0</c>
    /// for void steps, where <c>Status</c> is the success indicator, not Result-NULL inference).</summary>
    [Code("succeeded", "Completed; its result, when it has one, is stored.")]
    Succeeded = 100,

    /// <summary>Terminal failure of an <c>AtMostOnce</c> step, whose body threw or was refused before it ran.
    /// <c>Result</c> is NULL; <c>FailureMessage</c> says why; the handler receives <c>StepFailedException</c>.</summary>
    [Code(
        "failed",
        "An at-most-once step's body threw, or was refused before it ran, so no retry runs it, but a restart of the job does; the job's handler receives the failure."
    )]
    Failed = 200,

    /// <summary>Terminal ambiguity for an <c>AtMostOnce</c> step re-entered on replay before its outcome
    /// was recorded (the worker died mid-flight). The body is never re-invoked; it may have run zero or
    /// one times and the outcome is unknown. <c>Result</c> is NULL; parent receives
    /// <c>StepInterruptedException</c> and must reconcile against the external system.</summary>
    [Code(
        "interrupted",
        "A step that runs at most once was re-entered before it completed, so whether it ran is unknown; the job's handler receives the interruption."
    )]
    Interrupted = 230,
}
