using System.Data.Common;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Acta;

/// <summary>
/// A durable step and its keys for outside effects. The first database ask starts a transaction for the step's
/// writes and record. Earlier job operations stand on their own. From the first ask, a job operation throws
/// InvalidOperationException. Let errors leave the body to roll back. Await all work and leave commit,
/// rollback and disposal to Acta. With EF Core ask for GetDbContextAsync first.
/// </summary>
public sealed class StepContext
{
    private static readonly AsyncLocal<StepContext?> s_running = new();
    private static readonly AsyncLocal<StepContext?> s_inCall = new();
    private readonly ILogger? _log;
    private readonly Lock _gate = new();
    private readonly long _jobId;
    private readonly Func<CancellationToken, Task<DbTransaction>> _begin;
    private readonly JobsOperations? _jobs;
    private readonly JobRef _job;
    private (IAsyncDisposable Context, Func<string?> Check)[] _contexts = [];
    private volatile Task? _last;
    private bool _closed;
    private string? _atMostOnce;
    private WorkerWakeupPublisher? _wake;

    internal StepContext(string name, JobRef job)
        : this(0, static _ => throw new NotSupportedException(), name: name, job: job) { }

    internal StepContext(
        long jobId,
        Func<CancellationToken, Task<DbTransaction>> begin,
        IServiceProvider? services = null,
        JobsOperations? jobs = null,
        ILogger? log = null,
        string name = "",
        JobRef job = default,
        CancellationToken ct = default
    )
    {
        Name = name;
        _job = job;
        _log = log;
        _jobId = jobId;
        _begin = begin;
        _jobs = jobs;
        Services = services;
        CancellationToken = ct;
    }

    /// <summary>The attempt's token, under which the step and a package open what the body asks for.</summary>
    internal CancellationToken CancellationToken { get; }

    /// <summary>
    /// Install the step before the body runs. An ask inside an async helper can change the shared step but
    /// cannot set an AsyncLocal for its caller. The first reservation closes the job context even during open.
    /// </summary>
    internal static StepContext? Transactional => s_running.Value is { _last: not null } step ? step : null;

    /// <summary>A nested step inherits the enclosing body's refusal of suspension.</summary>
    internal static string? AtMostOnce => s_running.Value?._atMostOnce;

    internal void Enter(bool atMostOnce = false)
    {
        _atMostOnce = atMostOnce ? Name : AtMostOnce;
        s_running.Value = this;
    }

    /// <summary>
    /// Only enqueues in the body's flow on its transaction belong to the step. On the job's ledger the step
    /// wakes a worker after commit and refuses the running job as parent. Such an enqueue would lock the job
    /// before the step's record locks the job's state, the reverse of a cancel's order.
    /// </summary>
    internal static StepContext? RequireEnqueueTransaction(IDbSession session, DbTransaction? transaction = null)
    {
        var step = Transactional;
        if (step is not null && (transaction is null || !ReferenceEquals(transaction, step.Opened)))
        {
            throw step.Refuse(
                step.IsPeer(session)
                    ? "An enqueue on another ledger after the first database ask goes on the step's transaction. Pass it only for a ledger in the same database."
                    : "An enqueue after the first database ask goes on the step's transaction. Use step.EnqueueAsync."
            );
        }
        return step;
    }

    private bool IsPeer(IDbSession session) => _jobs is { } own && !ReferenceEquals(session, own.Session);

    internal static void Enqueue(IDbSession session, DbTransaction? transaction, long? parentJobId, WorkerWakeupPublisher wakeup)
    {
        if (RequireEnqueueTransaction(session, transaction) is not { } step || step.IsPeer(session))
        {
            return;
        }

        if (parentJobId == step._jobId)
        {
            throw step.Refuse(
                "An enqueue cannot name the running job as its parent. Enqueue the child with EnqueueChildAsync after the step."
            );
        }

        step._wake = wakeup;
    }

    /// <summary>The step's name, as it is stored: trimmed and lowercased.</summary>
    public string Name { get; }

    /// <summary>
    /// The key to send with the step's effect, such as Stripe's <c>RequestOptions.IdempotencyKey</c>, or to keep in a
    /// unique column of the step's own write: a UUID (version 8) in its dashed lowercase form, 36 characters, made from
    /// the job's UUID and the step's name. A job that runs one step name again after <c>ResetStateAsync</c>, as a
    /// permanent job does at every firing, sends the same key each time, so such a step takes the firing or the period
    /// in its name. A key from the business operation is the stronger choice where one exists, since two jobs for one
    /// order have two step keys.
    /// </summary>
    public string IdempotencyKey => Key(_job, Name);

    /// <summary>
    /// A key of its own for one of several effects a body has, such as a capture and a refund: the
    /// <see cref="IdempotencyKey"/> of this step and <paramref name="discriminator"/> together. A discriminator is a
    /// key (any text, trimmed, at most 128 UTF-16 code units) and holds no <c>/</c>.
    /// </summary>
    public string IdempotencyKeyFor(string discriminator)
    {
        discriminator = KeySyntax.Canonicalize(discriminator, nameof(discriminator));
        return discriminator.Contains('/', StringComparison.Ordinal)
            ? throw new ArgumentException("A discriminator must not hold '/'.", nameof(discriminator))
            : Key(_job, Name, discriminator);
    }

    /// <summary>
    /// SHA-256 over the UTF-8 of <c>{job uuid}/{step name}</c>, then <c>/{discriminator}</c> when there is one, its
    /// first 16 bytes stamped as a version 8 UUID (RFC 9562). A published form that never changes: the developer
    /// guide, "The key's derivation", states it byte for byte, and providers hold effects under the keys it gave.
    /// </summary>
    internal static string Key(JobRef job, string name, string? discriminator = null)
    {
        // At most 546 bytes: a uuid's 32 digits, two separators, a name of at most 128 ASCII characters, and a
        // discriminator of at most 128 UTF-16 code units, each at most three bytes of UTF-8.
        Span<byte> text = stackalloc byte[5 * NameSyntax.ExtendedMaxLength];
        job.Value.TryFormat(text, out var length, "N");
        text[length++] = (byte)'/';
        length += Encoding.UTF8.GetBytes(name, text[length..]);
        if (discriminator is not null)
        {
            text[length++] = (byte)'/';
            length += Encoding.UTF8.GetBytes(discriminator, text[length..]);
        }

        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(text[..length], hash);
        hash[6] = (byte)((hash[6] & 0x0F) | 0x80); // version 8
        hash[8] = (byte)((hash[8] & 0x3F) | 0x80); // the RFC 9562 variant
        return new Guid(hash[..16], bigEndian: true).ToString();
    }

    /// <summary>
    /// The step's connection. Set each command's transaction to the result of <see cref="GetDbTransactionAsync"/>.
    /// With EF Core ask for GetDbContextAsync first (package and namespace Acta.EntityFrameworkCore).
    /// Acta owns and disposes this connection. Do not close or dispose it.
    /// </summary>
    public Task<DbConnection> GetDbConnectionAsync() =>
        RunAsync(async () =>
        {
            await TransactionAsync();
            return OpenedConnection!;
        });

    /// <summary>
    /// The transaction Acta commits with the step's record. Pass it to each command, as in
    /// <c>connection.ExecuteAsync(sql, args, transaction)</c>. Repeated calls return the same transaction.
    /// With EF Core ask for GetDbContextAsync first (package and namespace Acta.EntityFrameworkCore).
    /// Acta owns and disposes this transaction. Do not commit, roll back or dispose it.
    /// </summary>
    public Task<DbTransaction> GetDbTransactionAsync() => RunAsync(TransactionAsync);

    /// <summary>
    /// Takes the next number on this transaction. Return it from the body to replay the same number.
    /// Other callers taking a number of this name wait until the transaction ends.
    /// With EF Core ask for GetDbContextAsync first (package and namespace Acta.EntityFrameworkCore).
    /// </summary>
    public Task<long> NextSequenceAsync(string name) =>
        RunAsync(async () =>
        {
            var canonical = SequenceName.Canonicalize(name);
            return await Jobs(nameof(NextSequenceAsync))
                .Sequences.NextSequenceAsync(await TransactionAsync(), canonical, CancellationToken);
        });

    /// <summary>
    /// Enqueues on the step's transaction. A new job becomes visible at commit. Use <paramref name="configure"/>
    /// for the same options as on <see cref="IJobs"/>. Start a child of the running job after the step.
    /// With EF Core ask for GetDbContextAsync first (package and namespace Acta.EntityFrameworkCore).
    /// </summary>
    public Task<EnqueueJobResponse> EnqueueAsync<TInput>(TInput input, Action<JobEnqueueOptionsBuilder>? configure = null)
        where TInput : notnull => EnqueueAsync(() => Jobs(nameof(EnqueueAsync)).CreateRequest(input, configure));

    /// <summary>
    /// Enqueues a request already made with <c>jobs.CreateRequest(...)</c> on the step's transaction.
    /// With EF Core ask for GetDbContextAsync first (package and namespace Acta.EntityFrameworkCore).
    /// </summary>
    [OverloadResolutionPriority(1)]
    public Task<EnqueueJobResponse> EnqueueAsync(EnqueueJobRequest request) => EnqueueAsync(() => request);

    /// <summary>Configure a prepared request with a record copy.</summary>
    [Obsolete(
        "A prepared request already has its options. Use request with { IdempotencyKey = key } or configure jobs.CreateRequest.",
        error: true
    )]
    public Task<EnqueueJobResponse> EnqueueAsync(EnqueueJobRequest request, Action<JobEnqueueOptionsBuilder> configure) =>
        throw new NotSupportedException("Configure the request before calling EnqueueAsync.");

    private Task<EnqueueJobResponse> EnqueueAsync(Func<EnqueueJobRequest> create) =>
        SubmitAsync(
            () => Snapshot(create()),
            async (request, ct) => await Jobs(nameof(EnqueueAsync)).EnqueueJobAsync(await TransactionAsync(), request, ct)
        );

    internal static EnqueueJobRequest Snapshot(EnqueueJobRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.Tags is { } tags ? request with { Tags = TagInput.NormalizeSet(tags, nameof(request.Tags), "job") } : request;
    }

    /// <inheritdoc cref="EnqueueAsync{TInput}(TInput, Action{JobEnqueueOptionsBuilder})"/>
    public Task<EnqueueJobResponse> EnqueueAsync<TInput>(JobCall<TInput> job, Action<JobEnqueueOptionsBuilder>? configure = null)
        where TInput : notnull => EnqueueAsync(() => Jobs(nameof(EnqueueAsync)).CreateRequest(job, configure));

    /// <inheritdoc cref="EnqueueAsync{TInput}(TInput, Action{JobEnqueueOptionsBuilder})"/>
    public Task<EnqueueJobResponse> EnqueueAsync<TInput, TResult>(
        JobCall<TInput, TResult> job,
        Action<JobEnqueueOptionsBuilder>? configure = null
    )
        where TInput : notnull
        where TResult : notnull => EnqueueAsync(() => Jobs(nameof(EnqueueAsync)).CreateRequest(job, configure));

    internal IServiceProvider? Services { get; }
    internal DbTransaction? Opened { get; private set; }
    internal DbConnection? OpenedConnection { get; private set; }

    internal bool HasContexts => _contexts.Length != 0;

    internal IAsyncDisposable? Context(Type type) => _contexts.FirstOrDefault(entry => entry.Context.GetType() == type).Context;

    internal bool HandedOut(object db) => ReferenceEquals(db, Context(db.GetType()));

    /// <summary>Only a call in its turn adds a context. Interceptors can read the previous snapshot during that call.</summary>
    internal void AddContext(IAsyncDisposable context, Func<string?> check) => _contexts = [.. _contexts, (context, check)];

    internal DbTransaction Start(DbTransaction transaction)
    {
        OpenedConnection = transaction.Connection ?? throw Refuse("The transaction has no connection.");
        Opened = transaction;
        return transaction;
    }

    private async Task<DbTransaction> TransactionAsync() => Opened ?? Start(await _begin(CancellationToken));

    internal Task<T> RunAsync<T>(Func<Task<T>> call) => SubmitAsync(() => call, static (invoke, _) => invoke());

    /// <summary>
    /// Reserve before any application code. Snapshot arguments on submission, run the write after its predecessor,
    /// and keep the chain intact even if preparation failed. Closing waits only for the last turn.
    /// </summary>
    internal async Task<T> SubmitAsync<TInput, T>(
        Func<TInput> prepare,
        Func<TInput, CancellationToken, Task<T>> call,
        CancellationToken ct = default
    )
    {
        if (ReferenceEquals(s_inCall.Value, this))
        {
            throw Refuse("Cannot start a call inside another step call. It would wait for itself.");
        }

        Task previous;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            if (_closed)
            {
                throw new ObjectDisposedException(
                    nameof(StepContext),
                    $"Step '{Name}' has ended: await every ask of the step before its body returns."
                );
            }
            previous = _last ?? Task.CompletedTask;
            _last = done.Task;
        }

        try
        {
            if (s_running.Value is { } current && !ReferenceEquals(current, this))
            {
                throw current.Refuse($"Cannot use step '{Name}' inside another step. Ask the current step instead.");
            }
            s_running.Value = this;
            s_inCall.Value = this;
            using var linked =
                ct.CanBeCanceled && CancellationToken.CanBeCanceled && ct != CancellationToken
                    ? CancellationTokenSource.CreateLinkedTokenSource(ct, CancellationToken)
                    : null;
            var token = linked?.Token ?? (ct.CanBeCanceled ? ct : CancellationToken);
            token.ThrowIfCancellationRequested();
            var input = prepare();
            await previous;
            token.ThrowIfCancellationRequested();
            return await call(input, token);
        }
        finally
        {
            await previous;
            done.SetResult();
        }
    }

    internal Task SealAsync()
    {
        lock (_gate)
        {
            _closed = true;
            return _last ?? Task.CompletedTask;
        }
    }

    internal InvalidOperationException Refuse(string message) => new($"Step '{Name}': {message}");

    internal void CheckForCommit()
    {
        foreach (var (_, check) in _contexts)
        {
            if (check() is { } reason)
            {
                throw new StepFailedException(Name, reason);
            }
        }
    }

    /// <summary>Wakes a worker for the jobs enqueued in the step's transaction, once it has committed.</summary>
    internal ValueTask WakeAsync() =>
        _wake?.WakeAsync(WorkerWakeupChannel.AllWorkerNamespaces, WorkerWakeupReason.WorkAvailable) ?? ValueTask.CompletedTask;

    /// <summary>Dispose the transaction through its owner unless the pool has already handed it to another caller.</summary>
    internal async ValueTask EndAsync()
    {
        await SealAsync();
        if (Opened is not { } transaction)
        {
            return;
        }

        Opened = null;
        // Dispose joiners before the first context, which owns the transaction and its connection.
        for (var i = _contexts.Length - 1; i > 0; i--)
        {
            await TryDisposeAsync(_contexts[i].Context);
        }

        if (!PassedOn(transaction, OpenedConnection!))
        {
            if (HasContexts && await TryDisposeAsync(_contexts[0].Context))
            {
                return;
            }
            if (!HasContexts)
            {
                await TryDisposeAsync(transaction);
            }
        }
        await TryDisposeAsync(OpenedConnection!);
    }

    private JobsOperations Jobs(string call) =>
        _jobs ?? throw new InvalidOperationException($"step.{call} needs a job that a worker runs: this step has no ledger.");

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

    /// <summary>Application disposal can throw even before returning its task. Cleanup must preserve the outcome.</summary>
    internal async Task<bool> TryDisposeAsync(IAsyncDisposable held)
    {
        var disposal = DisposeAsync();
        await disposal.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        var failure = disposal switch
        {
            { Exception: { } error } => error.GetBaseException(),
            { IsCanceled: true } => new TaskCanceledException(disposal),
            _ => null,
        };
        if (failure is not null && _log is not null)
        {
            ActaLog.StepDisposeFailed(new ActaLog.NonThrowingLogger(_log), failure, Name);
        }
        return disposal.IsCompletedSuccessfully;

        async Task DisposeAsync() => await held.DisposeAsync();
    }
}
