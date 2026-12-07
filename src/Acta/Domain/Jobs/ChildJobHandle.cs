namespace Acta;

/// <summary>
/// A child enqueue handle that carries the child's declared <typeparamref name="TResult"/> type, returned by
/// <see cref="JobContext.EnqueueChildAsync{TInput, TResult}(string, JobCall{TInput, TResult}, Action{JobEnqueueOptionsBuilder}?)"/>.
/// Passes directly to <see cref="JobContext.WaitChildAsync{TResult}(ChildJobHandle{TResult})"/>,
/// <see cref="JobContext.GetChildResultAsync{TResult}(ChildJobHandle{TResult})"/>, and everywhere
/// <see cref="EnqueueJobResponse"/> is accepted.
/// </summary>
public sealed record ChildJobHandle<TResult>(long JobId, JobRef JobRef, EnqueueJobAction Action) : EnqueueJobResponse(JobId, JobRef, Action)
    where TResult : notnull;
