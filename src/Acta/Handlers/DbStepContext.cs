using System.Data.Common;

namespace Acta;

/// <summary>
/// The database step a body runs for: the transaction Acta commits together with the step's record, and the step's
/// name and idempotency key. The first read of <see cref="Transaction"/> or <see cref="Connection"/> opens a connection
/// to the ledger's database and begins the transaction, on the calling thread; a body that reads neither has none. The
/// body never commits, rolls back or disposes the transaction, and uses neither once it has returned.
/// </summary>
public sealed class DbStepContext
{
    private static readonly AsyncLocal<DbStepContext?> s_running = new();

    private readonly Lock _gate = new();
    private readonly long _jobId;
    private readonly Func<DbTransaction> _begin;
    private readonly Func<DbTransaction, string, Task<long>>? _nextSequence;
    private StepContext _step;
    private DbTransaction? _transaction;
    private DbConnection? _connection;
    private WorkerWakeupPublisher? _wake;
    private bool _ended;
    private bool _adopted;

    internal DbStepContext(
        long jobId,
        Func<DbTransaction> begin,
        IServiceProvider? services = null,
        Func<DbTransaction, string, Task<long>>? nextSequence = null
    )
    {
        _jobId = jobId;
        _begin = begin;
        _nextSequence = nextSequence;
        Services = services;
    }

    /// <summary>The database step whose body the calling async flow is running, if any.</summary>
    internal static DbStepContext? Running => s_running.Value;

    /// <summary>Marks the calling async flow as this step's body: the mark ends with the async method that set it.</summary>
    internal void Enter() => s_running.Value = this;

    /// <summary>
    /// An enqueue in a caller's transaction while a database step's body runs. One that names the running job as its
    /// parent is refused: it would lock the job's row before the step's record locks the job's state row, the reverse of
    /// a cancel's order. Any other is taken as the step's own, so the step wakes a worker once it has committed.
    /// </summary>
    internal static void EnqueueInTransaction(long? parentJobId, WorkerWakeupPublisher wakeup)
    {
        if (Running is not { } step)
        {
            return;
        }

        if (parentJobId == step._jobId)
        {
            throw new InvalidOperationException(
                $"An enqueue in a transaction inside the database step '{step.Name}' cannot name the running job as its "
                    + "parent. Enqueue the child with EnqueueChildAsync after the step."
            );
        }

        step._wake = wakeup;
    }

    /// <summary>The step's name, as it is stored: trimmed and lowercased.</summary>
    public string Name => _step.Name;

    /// <inheritdoc cref="StepContext.IdempotencyKey"/>
    public string IdempotencyKey => _step.IdempotencyKey;

    /// <inheritdoc cref="StepContext.IdempotencyKeyFor(string)"/>
    public string IdempotencyKeyFor(string discriminator) => _step.IdempotencyKeyFor(discriminator);

    /// <summary>
    /// The step's transaction, to pass with every command of the body, as in
    /// <c>connection.ExecuteAsync(sql, args, step.Transaction)</c>, and to a transactional enqueue.
    /// </summary>
    public DbTransaction Transaction
    {
        get
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_ended, this);
                if (_transaction is null)
                {
                    var begun = _begin();
                    _connection = begun.Connection;
                    _transaction = begun;
                }
                return _transaction;
            }
        }
    }

    /// <summary>The connection <see cref="Transaction"/> is open on.</summary>
    public DbConnection Connection
    {
        get
        {
            _ = Transaction;
            return _connection!;
        }
    }

    /// <summary>
    /// The next number of the sequence <paramref name="name"/> (<see cref="ISequences"/>), taken on
    /// <see cref="Transaction"/>, so the number, what the body writes with it and the step's record are stored together or not
    /// at all. Return the number from the body: a replay answers it from the record. Every other take of the name waits until
    /// the step has committed.
    /// </summary>
    public Task<long> NextSequenceAsync(string name) =>
        _nextSequence is { } next
            ? next(Transaction, name)
            : throw new InvalidOperationException("step.NextSequenceAsync needs a job that a worker runs: this step has no ledger.");

    /// <summary>The transaction the body opened, or null when it opened none.</summary>
    internal DbTransaction? Opened
    {
        get
        {
            lock (_gate)
            {
                return _transaction;
            }
        }
    }

    /// <summary>The attempt's services, from which a package makes what it hands the body; null outside a worker.</summary>
    internal IServiceProvider? Services { get; }

    /// <summary>What a package handed the body, by type: each on the step's transaction, and disposed with the step.</summary>
    internal Dictionary<Type, IAsyncDisposable> Handed { get; } = [];

    /// <summary>Asked in order before the record: each answers why the step cannot commit, or null.</summary>
    internal List<Func<string?>> Refusals { get; } = [];

    /// <summary>
    /// Why this run of the body cannot commit though the next may, set by the package that found it: the attempt
    /// fails, nothing is stored, and the retry runs the step again.
    /// </summary>
    internal string? Spoiled { get; set; }

    /// <summary>Why the step cannot commit, or null.</summary>
    internal string? Refusal()
    {
        foreach (var refusal in Refusals)
        {
            if (refusal() is { } why)
            {
                return why;
            }
        }

        return null;
    }

    /// <summary>
    /// Takes as the step's a transaction a package began on a connection of its own, where that connection's own type
    /// mappings and credentials apply. The package ends both, with what it handed out.
    /// </summary>
    internal void Adopt(DbTransaction transaction)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_ended, this);
            if (_transaction is not null)
            {
                throw new InvalidOperationException($"The transaction of database step '{Name}' is already open.");
            }

            _connection = transaction.Connection;
            _transaction = transaction;
            _adopted = true;
        }
    }

    /// <summary>Wakes a worker for the jobs enqueued in the step's transaction, once it has committed.</summary>
    internal ValueTask WakeAsync() =>
        _wake?.WakeAsync(WorkerWakeupChannel.AllWorkerNamespaces, WorkerWakeupReason.WorkAvailable) ?? ValueTask.CompletedTask;

    /// <summary>Gives the body the step it runs as, whose idempotency key it reads.</summary>
    internal DbStepContext For(StepContext step)
    {
        _step = step;
        return this;
    }

    /// <summary>
    /// Ends the step's hold on the database: what a package handed out is disposed, an uncommitted transaction rolls
    /// back with its dispose, and the connection goes back to its pool. A teardown that fails is left to the database,
    /// which rolls back a connection it lost.
    /// </summary>
    internal async ValueTask EndAsync()
    {
        DbTransaction? transaction;
        lock (_gate)
        {
            _ended = true;
            transaction = _transaction;
        }

        var passedOn = transaction is not null && PassedOn(transaction, _connection!);
        if (_adopted && passedOn)
        {
            // The context that began the transaction would dispose it, so the step's connection alone is closed.
            await EndAsync(_connection!);
            return;
        }

        foreach (var handed in Handed.Values)
        {
            await EndAsync(handed);
        }

        // An adopted transaction ended above, with the context that began it and that context's connection.
        if (transaction is null || _adopted)
        {
            return;
        }

        if (!passedOn)
        {
            await EndAsync(transaction);
        }

        await EndAsync(_connection!);
    }

    /// <summary>
    /// Whether a dispose of <paramref name="transaction"/> could end another connection's work. Npgsql revives one
    /// transaction object per pooled connection for its next user: one the body disposed refuses to name its
    /// connection, and names a stranger's once the body closed the step's too.
    /// </summary>
    private static bool PassedOn(DbTransaction transaction, DbConnection connection)
    {
        try
        {
            return transaction.Connection is { } current && !ReferenceEquals(current, connection);
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }

    private static async ValueTask EndAsync(IAsyncDisposable held)
    {
        try
        {
            await held.DisposeAsync();
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException or IOException) { }
    }
}
