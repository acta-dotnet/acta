namespace Acta;

/// <summary>
/// Holds a manifest under a namespace other than the one it declares, in one container: the parallel test suites give
/// every spec a namespace of its own on a shared schema. A container that binds any manifest routes its typed enqueues
/// only among its bound manifests and workers, so the many manifests a test process loads never make an input
/// ambiguous; one that binds none routes by the namespaces manifests declare.
/// </summary>
internal static class NamespaceBindingExtensions
{
    /// <summary>A worker for <typeparamref name="TManifest"/> under <paramref name="jobNamespace"/>, which its calls and inputs enqueue to here.</summary>
    public static IActaBuilder AddWorker<TManifest>(
        this IActaBuilder builder,
        string jobNamespace,
        Action<IWorkerBuilder>? configure = null
    )
        where TManifest : class, IJobManifest
    {
        var acta = (ActaBuilder)builder;
        var manifest = TManifest.Descriptors;
        // The worker first: one it refuses must leave no binding behind.
        acta.AddWorker(jobNamespace, manifest, configure);
        return acta.Bind(jobNamespace, manifest);
    }

    /// <summary>Routes <typeparamref name="TManifest"/>'s calls and inputs to <paramref name="jobNamespace"/> with no worker, for an enqueue-only container.</summary>
    public static IActaBuilder BindNamespace<TManifest>(this IActaBuilder builder, string jobNamespace)
        where TManifest : class, IJobManifest => ((ActaBuilder)builder).Bind(jobNamespace, TManifest.Descriptors);
}
