namespace Acta.Tests.Conformance.Testing;

/// <summary>
/// The jobs of <typeparamref name="TManifest"/> as a manifest of another type, which declares another namespace, for a
/// host that runs them in a second namespace: a container overrides one manifest's namespace once.
/// </summary>
public sealed class CopyOf<TManifest> : IJobManifest
    where TManifest : IJobManifest
{
    private static readonly JobDescriptorManifest s_descriptors = TManifest.Descriptors with
    {
        JobNamespace = TManifest.Descriptors.JobNamespace + "-copy",
    };

    // Explicit: a generic type declares no public static member.
    static JobDescriptorManifest IJobManifest.Descriptors => s_descriptors;
}
