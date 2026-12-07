namespace Acta;

/// <summary>
/// Declares the durable route of a job input type in a shared contracts assembly, so enqueue-only hosts can call
/// <c>IJobs.EnqueueAsync(input)</c> without referencing the worker assembly that defines the <c>[Job]</c> handler.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, AllowMultiple = false, Inherited = false)]
public sealed class JobContractAttribute : Attribute
{
    public JobContractAttribute(string jobNamespace, string jobName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobNamespace);
        ArgumentException.ThrowIfNullOrWhiteSpace(jobName);
        JobNamespace = jobNamespace;
        JobName = jobName;
    }

    /// <summary>Lowercase kebab-case namespace owning the target job.</summary>
    public string JobNamespace { get; }

    /// <summary>Lowercase kebab-case name of the target job within <see cref="JobNamespace"/>.</summary>
    public string JobName { get; }

    /// <summary>Optional payload format name (e.g. <c>"json"</c>, <c>"bytes"</c>, or a custom format). Inferred when omitted.</summary>
    public string? Format { get; set; }

    /// <summary>Optional CLR result type produced by the target job, enabling typed wait/result checks and AOT validation.</summary>
    public Type? ResultType { get; set; }

    /// <summary>Optional payload format name for <see cref="ResultType"/>. Inferred when omitted.</summary>
    public string? ResultFormat { get; set; }
}
