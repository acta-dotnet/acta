using System.ComponentModel;

namespace Acta;

/// <summary>
/// The jobs of every generated manifest this process has loaded. Each generated manifest registers itself once, from a
/// module initializer that runs as its assembly loads, so an input or a typed read finds its job with no registration
/// call. Only generated code calls it.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class JobManifestRegistry
{
    private static readonly Lock s_gate = new();
    private static JobRouteRegistry s_routes = JobRouteRegistry.Empty;

    /// <summary>Adds <typeparamref name="TManifest"/>'s jobs under the namespace it declares; a repeat adds nothing.</summary>
    public static void Register<TManifest>()
        where TManifest : class, IJobManifest
    {
        var manifest = TManifest.Descriptors;
        lock (s_gate)
        {
            Volatile.Write(ref s_routes, s_routes.With(manifest.JobNamespace, manifest));
        }
    }

    /// <summary>The jobs registered so far, which a container that binds no namespace of its own routes by.</summary>
    internal static JobRouteRegistry Routes => Volatile.Read(ref s_routes);
}
