namespace Acta;

/// <summary>
/// A held lock: its row's kind, key, and slot in the worker's namespace, plus the per-hold CAS token minted at
/// acquire. A token, not a counter: delete-and-reacquire can never re-mint it, so a stale holder cannot free or
/// extend a successor's lock.
/// </summary>
internal readonly record struct LockToken(LockKindCode Kind, string Key, long Slot, Guid HoldToken);
