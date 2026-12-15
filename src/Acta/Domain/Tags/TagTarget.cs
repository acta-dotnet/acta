namespace Acta;

/// <summary>
/// Opaque address for one taggable target. Construct targets only through the named factory matching
/// the target type; the discriminator and lookup payload are intentionally not public contract data.
/// </summary>
public sealed class TagTarget
{
    private TagTarget(EntityKind entityCode, object lookup)
    {
        EntityCode = entityCode;
        Lookup = lookup;
    }

    internal EntityKind EntityCode { get; }
    internal object Lookup { get; }

    public static TagTarget ForTenant(string tenantName) =>
        new(EntityKind.Tenant, NameSyntax.CanonicalizeDataName(tenantName, nameof(tenantName), NameSyntax.ExtendedMaxLength));

    public static TagTarget ForNamespace(string jobNamespace) =>
        new(EntityKind.Namespace, NameSyntax.Canonicalize(jobNamespace, nameof(jobNamespace)));

    public static TagTarget ForDefinition(string jobNamespace, string jobName) =>
        new(
            EntityKind.Definition,
            (
                NameSyntax.Canonicalize(jobNamespace, nameof(jobNamespace)),
                NameSyntax.Canonicalize(jobName, nameof(jobName), NameSyntax.ExtendedMaxLength)
            )
        );

    public static TagTarget ForJob(JobLookup job) => new(EntityKind.Job, job);
}
