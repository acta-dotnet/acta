namespace Acta;

/// <summary>
/// The manifests one container, or one EF Core outbox, runs under a namespace other than the one each declares. They are
/// held by manifest type, so a manifest that builds its descriptors anew on every read is still one manifest.
/// </summary>
internal sealed class NamespaceOverrides
{
    private readonly Dictionary<Type, (string JobNamespace, JobDescriptorManifest Descriptors)> _overrides = [];

    /// <summary>Every overridden manifest, by its type, under its override.</summary>
    public IEnumerable<(Type Manifest, string JobNamespace, JobDescriptorManifest Descriptors)> Held =>
        _overrides.Select(o => (o.Key, o.Value.JobNamespace, o.Value.Descriptors));

    /// <summary>Holds <typeparamref name="TManifest"/> under <paramref name="jobNamespace"/>; the same name again changes nothing.</summary>
    public void Add<TManifest>(string jobNamespace)
        where TManifest : class, IJobManifest
    {
        jobNamespace = NameSyntax.Canonicalize(jobNamespace, nameof(jobNamespace), reserveSystem: true);
        if (
            _overrides.TryGetValue(typeof(TManifest), out var current)
            && !string.Equals(current.JobNamespace, jobNamespace, StringComparison.Ordinal)
        )
        {
            throw new InvalidOperationException(
                $"The namespace of {typeof(TManifest).FullName} is already overridden to '{current.JobNamespace}', so it cannot "
                    + $"also be '{jobNamespace}'. Override a manifest's namespace once."
            );
        }
        _overrides.TryAdd(typeof(TManifest), (jobNamespace, TManifest.Descriptors));
    }

    /// <summary>The namespace <paramref name="manifest"/> is overridden to, or null when it runs under the one it declares.</summary>
    public string? Of(Type manifest) => _overrides.TryGetValue(manifest, out var held) ? held.JobNamespace : null;
}
