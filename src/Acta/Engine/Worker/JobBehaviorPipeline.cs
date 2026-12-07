namespace Acta;

/// <summary>
/// Ordered pipeline-behavior resolvers for a worker; <see cref="Build"/> folds them around the innermost handler
/// invocation, once per attempt. Each resolver is a closed-generic <c>sp =&gt; sp.GetRequiredService&lt;TBehavior&gt;()</c>
/// captured at registration, so resolution stays reflection-free with no by-type lookup; an empty set returns the
/// innermost delegate unchanged, so dispatch matches the no-behavior path exactly.
/// </summary>
internal sealed class JobBehaviorPipeline(IReadOnlyList<Func<IServiceProvider, IJobPipelineBehavior>> resolvers)
{
    /// <summary>True when no pipeline behaviors are registered, so dispatch can call the handler invoker directly.</summary>
    public bool IsEmpty => resolvers.Count == 0;

    /// <summary>
    /// Builds the outer-to-inner chain around <paramref name="innermost"/> (the handler invocation
    /// wrapped as a no-arg delegate). The reverse fold makes the last-registered behavior wrap the
    /// handler first, so the first-registered ends up outermost.
    /// </summary>
    public JobBehaviorDelegate Build(
        IServiceProvider attemptServices,
        object request,
        JobContext ctx,
        JobBehaviorDelegate innermost,
        CancellationToken ct
    )
    {
        if (resolvers.Count == 0)
        {
            return innermost;
        }

        var next = innermost;
        for (var i = resolvers.Count - 1; i >= 0; i--)
        {
            var behavior = resolvers[i](attemptServices);
            var capturedNext = Once(next);
            next = () => behavior.InvokeAsync(request, ctx, capturedNext, ct);
        }
        return next;
    }

    /// <summary>
    /// A behavior must call next at most once: a second call would re-run the handler within the
    /// same attempt. The interface cannot enforce this, so each captured continuation is guarded.
    /// </summary>
    private static JobBehaviorDelegate Once(JobBehaviorDelegate next)
    {
        var called = 0;
        return () =>
        {
            return Interlocked.Exchange(ref called, 1) != 0
                ? throw new InvalidOperationException("A job pipeline behavior called next more than once.")
                : next();
        };
    }
}
