using System.Collections.Immutable;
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
    private static LoadedManifests s_loaded = new([], JobRouteRegistry.Empty);

    /// <summary>Adds <typeparamref name="TManifest"/>'s jobs under the namespace it declares; a repeat adds nothing.</summary>
    public static void Register<TManifest>()
        where TManifest : class, IJobManifest
    {
        var manifest = TManifest.Descriptors;
        lock (s_gate)
        {
            var manifests = s_loaded.Manifests;
            if (!manifests.Exists(m => m.Manifest == typeof(TManifest)))
            {
                manifests = manifests.Add((typeof(TManifest), manifest));
                var routes = JobRouteRegistry.Of(manifests.Select(m => (m.Descriptors.JobNamespace, m.Descriptors)));
                Volatile.Write(ref s_loaded, new LoadedManifests(manifests, routes));
            }
        }
    }

    /// <summary>What is registered so far; every container routes by it.</summary>
    internal static LoadedManifests Loaded => Volatile.Read(ref s_loaded);

    /// <summary>
    /// The registered manifests, by type, in the order they registered, and their jobs under the namespaces they declare.
    /// The routes are built once per registration, so a caller that holds no manifest of its own builds nothing.
    /// </summary>
    internal sealed record LoadedManifests(
        ImmutableList<(Type Manifest, JobDescriptorManifest Descriptors)> Manifests,
        JobRouteRegistry Routes
    );
}
