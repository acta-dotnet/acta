using System.Data.Common;

namespace Acta;

/// <summary>
/// Named counters of the ledger, for numbers an application gives out: an invoice's, an order's. A sequence exists from its
/// first take, which answers 1, or from <see cref="EnsureAsync"/>, and each later take answers one more. Taken in the
/// transaction that stores the row the number is for, the series has no gap and no duplicate. A name follows the rule for
/// a lane, up to 64 characters and not <c>locks_fence_seq</c>, Acta's own. It is one counter for the whole ledger, so a
/// year or a tenant that has a series of its own is part of the name (<c>$"invoice.{year}"</c>).
/// </summary>
public interface ISequences
{
    /// <summary>
    /// The next number, committed at once: unique and rising, with a gap where the caller does not use it. Refused with
    /// <see cref="InvalidOperationException"/> after the step's first database ask. Take the number with
    /// <see cref="StepContext.NextSequenceAsync"/>. A name a lane would refuse throws <see cref="ArgumentException"/>.
    /// </summary>
    Task<long> NextAsync(string name, CancellationToken ct = default);

    /// <summary>
    /// The next number, taken on <paramref name="transaction"/>, which the caller commits or rolls back: a rollback gives the
    /// number back, so it is final only at the commit. Every other take of <paramref name="name"/> waits until then, so
    /// take the number late, and several sequences in one order. When anything in the transaction fails, roll all of it back:
    /// a savepoint set after the take keeps the number. After the first database ask pass only the step's transaction.
    /// </summary>
    Task<long> NextAsync(DbTransaction transaction, string name, CancellationToken ct = default);

    /// <summary>
    /// Brings the sequence to at least <paramref name="atLeast"/>, so the next take answers a larger number: for a series the
    /// application already has, pass its last number. A sequence that does not exist is stored there, one below it is raised,
    /// and one at or above it is left alone, so none is ever lowered and the call can run at every start. Answers where the
    /// sequence stands. Committed at once, and refused after a step's first database ask.
    /// </summary>
    Task<long> EnsureAsync(string name, long atLeast, CancellationToken ct = default);

    /// <summary>
    /// Where the sequence stands, as committed: the last number it gave out, or the number <see cref="EnsureAsync"/> stored
    /// it at; null when it does not exist. It reads and takes nothing, so neither the number it answers nor the one after it
    /// is a number to give out: another take can come first. Refused with <see cref="InvalidOperationException"/> after a step's
    /// first database ask. A name a lane would refuse throws <see cref="ArgumentException"/>.
    /// </summary>
    Task<long?> GetCurrentAsync(string name, CancellationToken ct = default);

    /// <summary>
    /// The ledger's sequences and where each stands, by name ascending, one page at a time; Acta's own is not among them.
    /// Like <see cref="GetCurrentAsync"/> it takes nothing and is refused after a step's first database ask. A prefix holding a
    /// character no name can hold, or longer than a name, throws <see cref="ArgumentException"/>.
    /// </summary>
    Task<ListSequencesResponse> ListAsync(ListSequencesQuery? query = null, CancellationToken ct = default);
}
