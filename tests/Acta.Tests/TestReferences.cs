using System.Collections.Concurrent;
using Microsoft.CodeAnalysis;

namespace Acta.Tests;

/// <summary>
/// One metadata reference per assembly file for the whole run. A test that builds its own reads every platform assembly
/// again, and its compilation binds them again.
/// </summary>
internal static class TestReferences
{
    private static readonly ConcurrentDictionary<string, PortableExecutableReference> ByPath = new();

    public static PortableExecutableReference FromFile(string path) =>
        ByPath.GetOrAdd(path, static p => MetadataReference.CreateFromFile(p));
}
