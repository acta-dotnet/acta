namespace Acta;

/// <summary>
/// The route of one job, carried by its <see cref="JobCall{TInput}"/>: the namespace its manifest declares, the job
/// name, and the format its input travels in. A call enqueues by this route with no lookup.
/// </summary>
public readonly record struct JobContract<TInput>(string JobNamespace, string JobName, JobPayloadFormat InputFormat)
{
    /// <summary>The <c>namespace/job</c> form for user-facing output.</summary>
    public override string ToString() => $"{JobNamespace}/{JobName}";

    internal JobRoute Route => new(JobNamespace, JobName, InputFormat);
}

/// <summary>
/// The route of a job that returns a <typeparamref name="TResult"/>, carried by its
/// <see cref="JobCall{TInput, TResult}"/>.
/// </summary>
public readonly record struct JobContract<TInput, TResult>(string JobNamespace, string JobName, JobPayloadFormat InputFormat)
{
    /// <summary>The <c>namespace/job</c> form for user-facing output.</summary>
    public override string ToString() => $"{JobNamespace}/{JobName}";

    internal JobRoute Route => new(JobNamespace, JobName, InputFormat);
}
