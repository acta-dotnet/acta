using Acta;

namespace TestJobs;

/// <summary>Probe for a handler that takes the context and no token: answers its input's name beside the context's job name.</summary>
public static class ContextOnlyProbe
{
    public sealed record ContextOnlyInput(string Name);

    [Job("context-only-probe")]
    public static Task<string> Run(ContextOnlyInput input, JobContext ctx) => Task.FromResult($"{input.Name}:{ctx.JobName}");
}
