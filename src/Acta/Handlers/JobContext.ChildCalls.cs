using System.Diagnostics;

namespace Acta;

public abstract partial class JobContext
{
    /// <summary>
    /// <see cref="EnqueueChildAsync{TInput}(string, TInput, Action{JobEnqueueOptionsBuilder})"/> for a
    /// generated call: <c>ctx.EnqueueChildAsync("ship", ShippingJobs.Ship(order))</c>.
    /// </summary>
    public Task<EnqueueJobResponse> EnqueueChildAsync<TInput>(
        string name,
        JobCall<TInput> job,
        Action<JobEnqueueOptionsBuilder>? configure = null
    )
        where TInput : notnull
    {
        ThrowIfRefused(nameof(EnqueueChildAsync));
        return EnqueueChildCallAsync(name, job.Contract.Route, job.Input, configure);
    }

    /// <summary>
    /// <see cref="EnqueueChildAsync{TInput}(string, JobCall{TInput}, Action{JobEnqueueOptionsBuilder})"/> for a
    /// result-bearing generated call: the returned <see cref="ChildJobHandle{TResult}"/> carries <typeparamref name="TResult"/>
    /// into <see cref="WaitChildAsync{TResult}(ChildJobHandle{TResult})"/> and
    /// <see cref="GetChildResultAsync{TResult}(ChildJobHandle{TResult})"/> without repeating the type argument.
    /// </summary>
    public async Task<ChildJobHandle<TResult>> EnqueueChildAsync<TInput, TResult>(
        string name,
        JobCall<TInput, TResult> job,
        Action<JobEnqueueOptionsBuilder>? configure = null
    )
        where TInput : notnull
        where TResult : notnull
    {
        ThrowIfRefused(nameof(EnqueueChildAsync));
        var enqueued = await EnqueueChildCallAsync(name, job.Contract.Route, job.Input, configure);
        return new ChildJobHandle<TResult>(enqueued.JobId, enqueued.JobRef, enqueued.Action);
    }

    /// <summary>
    /// <see cref="CallChildAsync{TInput}(string, TInput, Action{JobEnqueueOptionsBuilder})"/> for a
    /// generated call of a job with no result.
    /// </summary>
    public async Task<JobOutcome> CallChildAsync<TInput>(
        string name,
        JobCall<TInput> job,
        Action<JobEnqueueOptionsBuilder>? configure = null
    )
        where TInput : notnull
    {
        ThrowIfRefused(nameof(CallChildAsync), suspends: true);
        return await SettleChildAsync(await EnqueueChildAsync(name, job, configure), timeout: null);
    }

    /// <summary>
    /// <see cref="CallChildAsync{TInput}(string, TInput, TimeSpan, Action{JobEnqueueOptionsBuilder})"/>
    /// for a generated call of a job with no result.
    /// </summary>
    public async Task<JobOutcome> CallChildAsync<TInput>(
        string name,
        JobCall<TInput> job,
        TimeSpan timeout,
        Action<JobEnqueueOptionsBuilder>? configure = null
    )
        where TInput : notnull
    {
        ThrowIfRefused(nameof(CallChildAsync), suspends: true);
        ToWaitTimeoutSeconds(timeout);
        return await SettleChildAsync(await EnqueueChildAsync(name, job, configure), timeout);
    }

    /// <summary>
    /// Enqueues the child a generated call names and waits for its outcome, typed by the job's result:
    /// <c>ctx.CallChildAsync("ship", ShippingJobs.Ship(order))</c> answers the child's outcome with its result, read
    /// from the execution the wait saw.
    /// </summary>
    public async Task<JobOutcome<TResult>> CallChildAsync<TInput, TResult>(
        string name,
        JobCall<TInput, TResult> job,
        Action<JobEnqueueOptionsBuilder>? configure = null
    )
        where TInput : notnull
        where TResult : notnull
    {
        ThrowIfRefused(nameof(CallChildAsync), suspends: true);
        return await SettleChildAsync<TResult>(await EnqueueChildAsync(name, job, configure), timeout: null);
    }

    /// <summary>
    /// Bounded twin of
    /// <see cref="CallChildAsync{TInput, TResult}(string, JobCall{TInput, TResult}, Action{JobEnqueueOptionsBuilder})"/>:
    /// on expiry the outcome reports <see cref="JobOutcome.TimedOut"/> with no value, and Acta cancels the child.
    /// </summary>
    public async Task<JobOutcome<TResult>> CallChildAsync<TInput, TResult>(
        string name,
        JobCall<TInput, TResult> job,
        TimeSpan timeout,
        Action<JobEnqueueOptionsBuilder>? configure = null
    )
        where TInput : notnull
        where TResult : notnull
    {
        ThrowIfRefused(nameof(CallChildAsync), suspends: true);
        ToWaitTimeoutSeconds(timeout);
        return await SettleChildAsync<TResult>(await EnqueueChildAsync(name, job, configure), timeout);
    }

    [DebuggerDisableUserUnhandledExceptions]
    private async Task<EnqueueJobResponse> EnqueueChildCallAsync<TInput>(
        string name,
        JobRoute route,
        TInput input,
        Action<JobEnqueueOptionsBuilder>? configure
    )
        where TInput : notnull
    {
        name = NameSyntax.CanonicalizeDurable(name, nameof(name));
        route.ThrowIfUninitialized();
        ArgumentNullException.ThrowIfNull(input);

        return await EnqueueChildCallCoreAsync(route, input, BuildChildOptions(name, configure), CancellationToken);
    }

    /// <summary>Subclass sink: child enqueue of a generated call, by the route its contract carries.</summary>
    private protected abstract Task<EnqueueJobResponse> EnqueueChildCallCoreAsync<TInput>(
        JobRoute route,
        TInput input,
        JobEnqueueOptions options,
        CancellationToken ct
    )
        where TInput : notnull;
}
