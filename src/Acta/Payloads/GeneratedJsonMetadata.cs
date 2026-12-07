using System.Collections.Concurrent;
using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Acta;

/// <summary>
/// Registry of reflection-free <see cref="JsonTypeInfo"/> factories emitted by <c>Acta.Generators</c> for generated
/// multi-parameter job input records. Only generated module initializers call it.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class GeneratedJsonMetadata
{
    private static readonly ConcurrentDictionary<Type, Func<JsonSerializerOptions, JsonTypeInfo>> Factories = new();

    /// <summary>Registers a reflection-free <see cref="JsonTypeInfo{T}"/> factory for <typeparamref name="T"/>.</summary>
    public static void Register<T>(Func<JsonSerializerOptions, JsonTypeInfo<T>> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        Factories.TryAdd(typeof(T), factory);
    }

    /// <summary>Resolver chained into <see cref="JsonJobPayloadSerializer"/> so generated argument records work under Native AOT.</summary>
    internal static IJsonTypeInfoResolver Resolver { get; } = new RegistryResolver();

    private sealed class RegistryResolver : IJsonTypeInfoResolver
    {
        public JsonTypeInfo? GetTypeInfo(Type type, JsonSerializerOptions options) =>
            Factories.TryGetValue(type, out var factory) ? factory(options) : null;
    }
}
