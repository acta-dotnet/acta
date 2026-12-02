namespace Acta;

/// <summary>
/// The route of one job, carried by its <see cref="JobCall{TInput}"/> or <see cref="JobCall{TInput, TResult}"/>: the
/// namespace its manifest declares, the job name, and the format its input travels in. A call enqueues by this route
/// with no lookup.
/// </summary>
public readonly record struct JobContract(string JobNamespace, string JobName, JobPayloadFormat InputFormat)
{
    /// <summary>The <c>namespace/job</c> form for user-facing output.</summary>
    public override string ToString() => $"{JobNamespace}/{JobName}";

    internal JobRoute Route => new(JobNamespace, JobName, InputFormat);
}
