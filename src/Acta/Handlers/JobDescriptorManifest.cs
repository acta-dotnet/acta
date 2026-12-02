using System.Collections.Immutable;

namespace Acta;

/// <summary>
/// Generator-emitted manifest of every <see cref="JobDescriptor"/> declared in an <see cref="IJobManifest"/>-bearing
/// assembly, and the namespace its jobs run in. Source-time facts only.
/// </summary>
public sealed record JobDescriptorManifest(string JobNamespace, ImmutableArray<JobDescriptor> Descriptors);
