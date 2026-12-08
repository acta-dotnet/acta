namespace Acta;

/// <summary>
/// Captured at UseActa time when the process was started in CLI mode: the args after the
/// reserved word and the namespaces of the container's workers, with the ones a test container binds (for
/// idempotency-key defaulting). A manifest the process merely loaded adds none: which are loaded by then is chance.
/// </summary>
internal sealed class CliInvocation
{
    public readonly IReadOnlyList<string> Args;
    public readonly IReadOnlyList<string> Namespaces;

    public CliInvocation(IReadOnlyList<string> Args, IReadOnlyList<string> Namespaces)
    {
        this.Args = Args;
        this.Namespaces = Namespaces;
    }
}
