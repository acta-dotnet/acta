using System.Text.Json.Serialization;

namespace Acta;

/// <summary>
/// What a <c>locks</c> row is: a named lock a handler holds, one concurrency slot, a rate limit's meter, or the turn a rate
/// limit gave a waiting job. Keys are separate for each kind, so a lock never collides with a meter of the same key.
/// </summary>
/// <remarks>One table, <c>locks</c>, holds every kind, keyed by <c>(namespace_id, lock_kind_code, lock_key, slot)</c>.</remarks>
[JsonConverter(typeof(LockKindCodeJsonConverter))]
[CodeKind("lock-kind")]
public enum LockKindCode : byte
{
    [Code("unspecified", "Lock kind not recognized by this build; the row was written by a newer Acta.")]
    Unspecified = 0,

    /// <summary>A lock a handler holds through <c>RunWithLockAsync</c>, slot 0.</summary>
    [Code("lock", "A named lock a handler holds while its critical section runs; one row per name.")]
    Lock = 10,

    /// <summary>One slot of a concurrency key, numbered from 0 to one less than its limit.</summary>
    [Code("concurrency", "One slot of a concurrency key, held while a job of the key runs; the slots are numbered from 0.")]
    Concurrency = 20,

    /// <summary>A rate limit's meter, slot 0: its next free turn and the instant it next allows a start.</summary>
    [Code("rate", "A rate limit's meter, one per rate name: the next free turn and the instant it next allows a start.")]
    Rate = 30,

    /// <summary>The turn a rate limit gave a waiting job, its slot the job's id.</summary>
    [Code("turn", "The turn a rate limit gave a job that waits for it, one per job.")]
    Turn = 40,
}
