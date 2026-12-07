using System.Data.Common;

namespace Acta;

/// <summary>
/// Persistent writer connection and prepared-command cache held by a single-writer provider under its serialized
/// write queue. Owned sessions acquire a lease on the process-static writer slot for their database identity and
/// release it on disposal.
/// </summary>
internal interface IOwnedWriteSession : IAsyncDisposable, IDisposable
{
    /// <summary>
    /// Marks a write in progress on this slot so disposal waits for active database work without waiting on an
    /// externally held write queue. Must always be paired with <see cref="ExitWrite"/>.
    /// </summary>
    ValueTask EnterWriteAsync(CancellationToken ct);

    /// <summary>Releases the active-write mark acquired by <see cref="EnterWriteAsync"/>.</summary>
    void ExitWrite();

    /// <summary>
    /// Returns the open persistent writer connection, rolling back any stale transaction left by an interrupted
    /// call or reopening the connection when broken. Must be called under the session's write queue.
    /// </summary>
    ValueTask<DbConnection> OpenWriterAsync(CancellationToken ct);

    /// <summary>
    /// Binds parameters, applies inline SQL shaping, and returns a prepared cached command when the shaped SQL is
    /// cacheable; otherwise returns a one-shot command on <paramref name="connection"/>.
    /// </summary>
    DbCommand PrepareWriteCommand(
        DbConnection connection,
        DbTransaction? transaction,
        string sql,
        int timeoutSeconds,
        Action<DbCommand> bind,
        out bool cached
    );

    /// <summary>
    /// Returns a command produced by <see cref="PrepareWriteCommand"/>: clears transient state on cached commands,
    /// evicts cached commands that faulted, and disposes uncached commands.
    /// </summary>
    void ReturnWriteCommand(DbCommand command, bool cached, bool faulted);

    /// <summary>
    /// Ensures the persistent writer has no lingering transaction or broken handle after a failed or cancelled
    /// write attempt. Tears down and resets the writer if rollback fails or the error is fatal.
    /// </summary>
    void RecoverAfterFailure(DbConnection connection, Exception? exception);
}
