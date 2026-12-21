using System.Text.Json.Serialization;

namespace Acta;

/// <summary>
/// What a checkpoint holds: one of the durable values a job keeps between attempts. Names are separate for each kind, so a variable never
/// collides with a signal or a child of the same name.
/// </summary>
/// <remarks>One table, <c>checkpoints</c>, holds every kind, keyed by <c>(job_id, checkpoint_kind_code, checkpoint_name)</c>.</remarks>
[JsonConverter(typeof(CheckpointKindJsonConverter))]
[CodeKind("checkpoint-kind")]
public enum CheckpointKind : byte
{
    [Code("unspecified", "Checkpoint kind not recognized by this build; the row was written by a newer Acta.")]
    Unspecified = 0,

    /// <summary>User variable written by <c>SetVariableAsync</c> / <c>GetOrSetVariableAsync</c>.</summary>
    [Code("variable", "A variable a handler sets; the last write wins.")]
    Variable = 10,

    /// <summary>Signal raised by <c>RaiseSignalAsync</c> and awaited by <c>ctx.WaitSignalAsync</c>.</summary>
    [Code("signal", "A signal; pending while awaited, set once raised.")]
    Signal = 20,

    /// <summary>Durable sleep timer armed by <c>ctx.SleepAsync</c>.</summary>
    [Code("timer", "A durable sleep timer; pending until due, consumed when the handler runs again past the due time.")]
    Timer = 30,

    /// <summary>The job's single progress checkpoint, written by <c>ctx.SetProgressAsync</c>.</summary>
    [Code("progress", "The job's progress, one per job; the last write wins.")]
    Progress = 40,

    /// <summary>A child's outcome, recorded on its parent when the child ends.</summary>
    [Code("child", "One child's outcome as its parent holds it; pending while awaited, set when the child ends.")]
    Child = 50,

    /// <summary>
    /// The engine's firing envelope, one <c>sys.firing</c> checkpoint per scheduled job: the contributing schedules and
    /// occurrences an admission froze, Pending while the firing is outstanding and settled with its outcome. Owned by
    /// the scheduler, never by the handler: <c>ResetJobState</c> leaves it alone and the checkpoint read omits it.
    /// </summary>
    [Code(
        "firing",
        "The record of one scheduled firing of a permanent job or of a per-occurrence job; pending while outstanding, then settled with the outcome. It survives a handler's state reset."
    )]
    Firing = 60,

    /// <summary>
    /// The engine's count of the job's state resets, one <c>sys.reset</c> checkpoint per job that has reset its state:
    /// its <c>version</c> is the count, and a job with no such row has never reset. A step's record lands only while
    /// the count is the one its body began under. <c>ResetJobState</c> adds one to it and deletes the rest, and the
    /// checkpoint read omits it.
    /// </summary>
    [Code(
        "reset",
        "The count of the job's state resets, one record per job that has reset its state; the row's version is the count. It survives a handler's state reset, which adds one to it."
    )]
    Reset = 70,
}
