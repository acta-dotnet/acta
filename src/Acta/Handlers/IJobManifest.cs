namespace Acta;

/// <summary>
/// Generator-emitted manifest carrying the descriptor of every <c>[Job]</c>-decorated handler of one namespace. Its
/// namespace is a compile-time fact, set by <see cref="JobNamespaceAttribute"/>, and
/// <c>IActaBuilder.AddWorker&lt;TManifest&gt;</c> runs a worker for it.
/// </summary>
public interface IJobManifest
{
    /// <summary>
    /// Generator-emitted manifest: the namespace and every <see cref="JobDescriptor"/> in it.
    /// </summary>
    static abstract JobDescriptorManifest Descriptors { get; }
}
