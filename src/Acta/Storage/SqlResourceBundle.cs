using System.IO.Compression;
using System.Reflection;
using System.Text;

namespace Acta;

/// <summary>
/// Reads a deflated SQL bundle (<c>{AssemblyName}.Operations.bundle</c> or <c>{AssemblyName}.Migrations.bundle</c>)
/// packed at build time. Each entry stores its logical name and verbatim UTF-8 bytes so inflation yields the exact
/// authored SQL.
/// </summary>
internal static class SqlResourceBundle
{
    public const string OperationsSuffix = ".Operations.bundle";
    public const string MigrationsSuffix = ".Migrations.bundle";

    private static ReadOnlySpan<byte> Utf8Bom => [0xEF, 0xBB, 0xBF];

    /// <summary>
    /// Reads every <c>(LogicalName, Content)</c> entry from <paramref name="resourceName"/> in
    /// <paramref name="assembly"/>, or returns an empty list when the assembly carries no such bundle.
    /// </summary>
    public static IReadOnlyList<(string LogicalName, string Content)> Read(Assembly assembly, string resourceName)
    {
        using var stream = assembly.GetManifestResourceStream(resourceName);
        if (stream is null)
        {
            return [];
        }

        using var deflate = new DeflateStream(stream, CompressionMode.Decompress, leaveOpen: true);
        using var reader = new BinaryReader(deflate, Encoding.UTF8, leaveOpen: true);
        var count = reader.ReadInt32();
        var entries = new List<(string LogicalName, string Content)>(count);
        for (var i = 0; i < count; i++)
        {
            var name = reader.ReadString();
            var length = reader.ReadInt32();
            var bytes = reader.ReadBytes(length);
            if (bytes.Length != length)
            {
                throw new InvalidDataException($"Truncated SQL bundle entry '{name}' in '{resourceName}'.");
            }

            entries.Add((name, DecodeUtf8(bytes)));
        }

        return entries;
    }

    private static string DecodeUtf8(byte[] bytes)
    {
        var span = bytes.AsSpan();
        if (span.StartsWith(Utf8Bom))
        {
            span = span[Utf8Bom.Length..];
        }

        return Encoding.UTF8.GetString(span);
    }
}
