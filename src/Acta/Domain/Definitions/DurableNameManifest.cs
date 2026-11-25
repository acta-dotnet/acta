namespace Acta;

/// <summary>The durable-name manifest a definition stores: the text <see cref="JobDescriptor.DurableNames"/> carries.</summary>
internal static class DurableNameManifest
{
    /// <summary>The manifest of a handler no generator read: no name, and every kind unknown.</summary>
    public const string AllUnknown = """{"manifest":1,"names":[],"unknown":["child","signal","step","timer","variable"]}""";

    /// <summary>The manifest <paramref name="descriptor"/> stores.</summary>
    public static string Of(JobDescriptor descriptor) => descriptor.DurableNames ?? AllUnknown;
}
