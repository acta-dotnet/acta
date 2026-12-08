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
    private static LoadedManifests s_loaded = new([], [], JobRouteRegistry.Empty);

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
                var contracts = s_loaded.Contracts;
                var routes = JobRouteRegistry.Of(manifests.Select(m => (m.Descriptors.JobNamespace, m.Descriptors)), contracts);
                Volatile.Write(ref s_loaded, new LoadedManifests(manifests, contracts, routes));
            }
        }
    }

    /// <summary>Adds a <c>[JobContract]</c> input type's route for enqueue-only hosts; a repeat adds nothing.</summary>
    public static void RegisterContract(
        Type inputType,
        string jobNamespace,
        string jobName,
        JobPayloadFormat inputFormat,
        Type? resultType = null,
        JobPayloadFormat? resultFormat = null
    )
    {
        ArgumentNullException.ThrowIfNull(inputType);
        ArgumentException.ThrowIfNullOrWhiteSpace(jobNamespace);
        ArgumentException.ThrowIfNullOrWhiteSpace(jobName);
        var entry = new JobContractEntry(inputType, jobNamespace, jobName, inputFormat, resultType, resultFormat);
        lock (s_gate)
        {
            var contracts = s_loaded.Contracts;
            if (!contracts.Contains(entry))
            {
                contracts = contracts.Add(entry);
                var manifests = s_loaded.Manifests;
                var routes = JobRouteRegistry.Of(manifests.Select(m => (m.Descriptors.JobNamespace, m.Descriptors)), contracts);
                Volatile.Write(ref s_loaded, new LoadedManifests(manifests, contracts, routes));
            }
        }
    }

    /// <summary>What is registered so far; every container routes by it.</summary>
    internal static LoadedManifests Loaded => Volatile.Read(ref s_loaded);

    /// <summary>
    /// The registered manifests and standalone <c>[JobContract]</c> entries, and their combined routes.
    /// The routes are built once per registration, so a caller that holds no manifest of its own builds nothing.
    /// </summary>
    internal sealed class LoadedManifests
    {
        public readonly ImmutableList<(Type Manifest, JobDescriptorManifest Descriptors)> Manifests;
        public readonly ImmutableList<JobContractEntry> Contracts;
        public readonly JobRouteRegistry Routes;

        public LoadedManifests(
            ImmutableList<(Type Manifest, JobDescriptorManifest Descriptors)> Manifests,
            ImmutableList<JobContractEntry> Contracts,
            JobRouteRegistry Routes
        )
        {
            this.Manifests = Manifests;
            this.Contracts = Contracts;
            this.Routes = Routes;
        }
    }

    /// <summary>A standalone <c>[JobContract]</c> registration loaded from a contracts assembly.</summary>
    internal sealed record JobContractEntry(
        Type InputType,
        string JobNamespace,
        string JobName,
        JobPayloadFormat InputFormat,
        Type? ResultType,
        JobPayloadFormat? ResultFormat
    );
}
