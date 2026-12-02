using System.Collections.Immutable;

namespace Acta;

/// <summary>
/// The jobs of a set of manifests, each manifest under the namespace its jobs run in: by input type for the input form
/// of a typed enqueue, by namespace and job name for the type checks of a typed read, and by declared namespace for a
/// generated call. Immutable, so a reader never takes a lock: <see cref="With"/> answers a new registry.
/// </summary>
internal sealed class JobRouteRegistry
{
    public static readonly JobRouteRegistry Empty = new([]);

    private readonly ImmutableArray<(string JobNamespace, JobDescriptorManifest Manifest)> _manifests;
    private readonly Dictionary<Type, List<JobRoute>> _routesByInput = [];
    private readonly Dictionary<(string Namespace, string JobName), JobDescriptor?> _descriptors = [];
    private readonly Dictionary<(string Declared, string JobName), List<string>> _namespacesByCall = [];

    private JobRouteRegistry(ImmutableArray<(string JobNamespace, JobDescriptorManifest Manifest)> manifests)
    {
        _manifests = manifests;
        foreach (var (jobNamespace, manifest) in manifests)
        {
            foreach (var descriptor in manifest.Descriptors)
            {
                // One job held twice keeps one route. Two manifests that give a job of one name different formats keep
                // both, so the input form reads them as the ambiguity they are.
                var routes = _routesByInput.TryGetValue(descriptor.InputType, out var list)
                    ? list
                    : _routesByInput[descriptor.InputType] = [];
                var route = new JobRoute(jobNamespace, descriptor.JobName, descriptor.InputPayloadFormat);
                if (!routes.Contains(route))
                {
                    routes.Add(route);
                }

                // Two manifests that give a job of one name different types leave a typed read nothing to check by.
                var job = (jobNamespace, descriptor.JobName);
                if (
                    !_descriptors.TryAdd(job, descriptor)
                    && _descriptors[job] is { } known
                    && (known.InputType != descriptor.InputType || known.ResultType != descriptor.ResultType)
                )
                {
                    _descriptors[job] = null;
                }

                var call = (manifest.JobNamespace, descriptor.JobName);
                var held = _namespacesByCall.TryGetValue(call, out var names) ? names : _namespacesByCall[call] = [];
                if (!held.Contains(jobNamespace))
                {
                    held.Add(jobNamespace);
                }
            }
        }
    }

    /// <summary>This registry with <paramref name="manifest"/>'s jobs under <paramref name="jobNamespace"/>, added once.</summary>
    public JobRouteRegistry With(string jobNamespace, JobDescriptorManifest manifest) =>
        _manifests.Contains((jobNamespace, manifest)) ? this : new([.. _manifests, (jobNamespace, manifest)]);

    /// <summary>The namespaces the jobs run in.</summary>
    public IEnumerable<string> Namespaces => _manifests.Select(m => m.JobNamespace).Distinct(StringComparer.Ordinal);

    /// <summary>Every job's descriptor, once.</summary>
    public IEnumerable<JobDescriptor> Descriptors => _manifests.SelectMany(m => m.Manifest.Descriptors).Distinct();

    /// <summary>The routes of every job that takes <paramref name="inputType"/>.</summary>
    public IReadOnlyList<JobRoute> RoutesTaking(Type inputType) => _routesByInput.TryGetValue(inputType, out var routes) ? routes : [];

    /// <summary>
    /// The descriptor of a job in a namespace, or null for a job no manifest here declares, or that two declare with
    /// different types.
    /// </summary>
    public JobDescriptor? Find(string jobNamespace, string jobName) =>
        _descriptors.TryGetValue((jobNamespace, jobName), out var descriptor) ? descriptor : null;

    /// <summary>
    /// The namespace a generated call goes to: the one the manifest that declares the job under
    /// <paramref name="declaredNamespace"/> is held under here, or the declared one when no manifest here declares the
    /// job. Throws when it is held under several.
    /// </summary>
    public string Bind(string declaredNamespace, string jobName) =>
        !_namespacesByCall.TryGetValue((declaredNamespace, jobName), out var held) ? declaredNamespace
        : held.Count == 1 ? held[0]
        : throw new InvalidOperationException(
            $"Job '{jobName}' is registered in multiple namespaces ({string.Join(", ", held)}). Set "
                + "JobEnqueueOptions.JobNamespace to disambiguate."
        );

    /// <summary>
    /// The route of the one job that takes <paramref name="inputType"/>, within <paramref name="namespaceHint"/>
    /// (<c>JobEnqueueOptions.JobNamespace</c>) when one is given. Throws when no job takes it, none in the hinted
    /// namespace does, or several do, and points the caller at the job's generated call, which names the job.
    /// </summary>
    public JobRoute Resolve(Type inputType, string? namespaceHint)
    {
        if (!_routesByInput.TryGetValue(inputType, out var routes))
        {
            throw new InvalidOperationException(
                $"No job in this process takes input type '{inputType.FullName}'. Enqueue with the job's generated call, "
                    + "which names the job, or use the raw EnqueueJobRequest path."
            );
        }

        if (namespaceHint is not null)
        {
            var scoped = routes.Where(r => string.Equals(r.Namespace, namespaceHint, StringComparison.Ordinal)).ToList();
            if (scoped.Count == 0)
            {
                throw new InvalidOperationException(
                    $"Input type '{inputType.FullName}' is not registered in namespace '{namespaceHint}'. "
                        + $"Registered namespaces: {string.Join(", ", routes.Select(r => r.Namespace).Distinct(StringComparer.Ordinal))}."
                );
            }
            return scoped.Count > 1 ? throw AmbiguousWithinNamespace(inputType, namespaceHint, scoped) : scoped[0];
        }

        if (routes.Count > 1)
        {
            var ns = routes[0].Namespace;
            if (routes.All(r => string.Equals(r.Namespace, ns, StringComparison.Ordinal)))
            {
                throw AmbiguousWithinNamespace(inputType, ns, routes);
            }

            var candidates = string.Join(", ", routes.Select(r => $"{r.Namespace}/{r.JobName}"));
            // A job registered in several namespaces is not picked by its generated call alone: only the namespace picks it.
            var oneJobInSeveral = routes.GroupBy(r => r.JobName, StringComparer.Ordinal).Any(g => g.Count() > 1);
            throw new InvalidOperationException(
                $"Input type '{inputType.FullName}' maps to multiple jobs ({candidates}). "
                    + (
                        oneJobInSeveral
                            ? "Set JobEnqueueOptions.JobNamespace to pick one namespace, with the input or with the job's generated "
                                + "call, or use the raw EnqueueJobRequest path."
                            : "Enqueue with the job's generated call, which names the job. Otherwise set "
                                + "JobEnqueueOptions.JobNamespace to pick one namespace, or use the raw EnqueueJobRequest path."
                    )
            );
        }

        return routes[0];
    }

    private static InvalidOperationException AmbiguousWithinNamespace(Type inputType, string ns, IReadOnlyList<JobRoute> scoped) =>
        new(
            $"Input type '{inputType.FullName}' maps to multiple jobs in namespace '{ns}' "
                + $"({string.Join(", ", scoped.Select(r => r.JobName))})"
                + (inputType == typeof(NoInput) ? ": several no-input jobs share NoInput" : "")
                + ". Enqueue with the job's generated call, which names the job, or use the raw EnqueueJobRequest path."
        );
}
