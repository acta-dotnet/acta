using System;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Text;
using Acta.Generators;
using static Acta.Generators.Internal.DbProjectionGenerator;

namespace Acta.Generators.Internal;

/// <summary>Writes the projection binders and the resolver that hands each projected row its binder.</summary>
internal static class ProjectionSourceWriter
{
    internal static string EmitNamespaceBinder(string namespaceName, ImmutableArray<ProjectionInfo> projections)
    {
        var sb = NewSourceBuilder();
        AppendNamespace(sb, namespaceName);
        sb.AppendLine("internal static partial class DbProjectionBinder");
        sb.AppendLine("{");
        foreach (var projection in projections)
        {
            AppendBindMethod(sb, projection);
        }
        AppendResolverMethod(sb, projections);
        sb.AppendLine("}");
        return sb.ToString();
    }

    internal static string EmitResolver(ImmutableArray<ProjectionInfo> projections)
    {
        var targets = projections
            .Select(static p => p.NamespaceName)
            .Distinct(StringComparer.Ordinal)
            .Select(static ns => string.IsNullOrEmpty(ns) ? "global::DbProjectionBinder" : "global::" + ns + ".DbProjectionBinder")
            .OrderBy(static t => t, StringComparer.Ordinal)
            .ToArray();

        var sb = NewSourceBuilder();
        sb.AppendLine("namespace Acta;");
        sb.AppendLine();
        sb.AppendLine("internal static class DbProjectionResolver");
        sb.AppendLine("{");
        sb.AppendLine("    public static Func<DbDataReader, T> Resolve<T>(string? ledger = null)");
        sb.AppendLine("    {");
        sb.AppendLine("        Func<DbDataReader, T>? read = null;");
        sb.AppendLine("        TryResolveGenerated(ref read, ledger);");
        sb.AppendLine(
            "        return read ?? throw new InvalidOperationException($\"No provider projection binder for '{typeof(T).FullName ?? typeof(T).Name}'.\");"
        );
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine("    private static void TryResolveGenerated<T>(ref Func<DbDataReader, T>? read, string? ledger)");
        sb.AppendLine("    {");
        foreach (var target in targets)
        {
            sb.AppendLine($"        {target}.{ResolverMethodName}(ref read, ledger);");
        }
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.Append(RowBindingSource);
        sb.AppendLine("}");
        return sb.ToString();
    }

    /// <summary>
    /// A <c>[DbProjection(ByName = true)]</c> row binds by column name: ordinals are looked up on the first row and reused
    /// for the rest of the reader. Every other row binds by position in SELECT order, forwarding the query's ledger name.
    /// </summary>
    internal const string RowBindingSource = """
            private static readonly int[][] SequentialOrdinalCache = BuildSequentialOrdinalCache();
            private static readonly System.Collections.Concurrent.ConcurrentDictionary<(Type ReaderType, string Projection), CachedByNameOrdinals> ByNameCache = new();

            private sealed class CachedByNameOrdinals(string[] actualNames, int[] ordinals)
            {
                public readonly string[] ActualNames = actualNames;
                public readonly int[] Ordinals = ordinals;
            }

            private static int[][] BuildSequentialOrdinalCache()
            {
                var cache = new int[65][];
                for (var len = 0; len < cache.Length; len++)
                {
                    var ordinals = new int[len];
                    for (var i = 0; i < len; i++)
                    {
                        ordinals[i] = i;
                    }
                    cache[len] = ordinals;
                }
                return cache;
            }

            private static int[] SequentialOrdinals(int columns)
            {
                if ((uint)columns < (uint)SequentialOrdinalCache.Length)
                {
                    return SequentialOrdinalCache[columns];
                }

                var ordinals = new int[columns];
                for (var i = 0; i < columns; i++)
                {
                    ordinals[i] = i;
                }
                return ordinals;
            }

            private static class PositionCache<T>
            {
                public static Func<DbDataReader, T>? Default;
                public static System.Collections.Concurrent.ConcurrentDictionary<string, Func<DbDataReader, T>>? ByLedger;
            }

            internal static Func<DbDataReader, T> ByPosition<T>(int columns, Func<DbDataReader, int[], string?, T> bind, string? ledger)
            {
                if (ledger is null)
                {
                    var cached = System.Threading.Volatile.Read(ref PositionCache<T>.Default);
                    if (cached is not null)
                    {
                        return cached;
                    }

                    var ordinals = SequentialOrdinals(columns);
                    Func<DbDataReader, T> created = r => bind(r, ordinals, null);
                    System.Threading.Volatile.Write(ref PositionCache<T>.Default, created);
                    return created;
                }

                var byLedger = System.Threading.LazyInitializer.EnsureInitialized(
                    ref PositionCache<T>.ByLedger,
                    static () => new System.Collections.Concurrent.ConcurrentDictionary<string, Func<DbDataReader, T>>(StringComparer.Ordinal)
                );
                return byLedger.GetOrAdd(
                    ledger,
                    static (name, state) =>
                    {
                        var ordinals = SequentialOrdinals(state.Columns);
                        var b = state.Bind;
                        return r => b(r, ordinals, name);
                    },
                    (Columns: columns, Bind: bind)
                );
            }

            internal static Func<DbDataReader, T> ByName<T>(string projection, string[] columns, Func<DbDataReader, int[], string?, T> bind, string? ledger)
            {
                DbDataReader? reader = null;
                var ordinals = Array.Empty<int>();
                return r =>
                {
                    if (!ReferenceEquals(r, reader))
                    {
                        ordinals = ResolveByNameOrdinals(r, projection, columns);
                        reader = r;
                    }

                    return bind(r, ordinals, ledger);
                };
            }

            private static int[] ResolveByNameOrdinals(DbDataReader r, string projection, string[] columns)
            {
                var key = (r.GetType(), projection);
                if (ByNameCache.TryGetValue(key, out var cached) && MatchesSchema(r, cached.ActualNames))
                {
                    return cached.Ordinals;
                }

                var (actual, ordinals) = Ordinals(r, projection, columns);
                ByNameCache[key] = new CachedByNameOrdinals(actual, ordinals);
                return ordinals;
            }

            private static bool MatchesSchema(DbDataReader r, string[] expected)
            {
                if (r.FieldCount != expected.Length)
                {
                    return false;
                }

                for (var i = 0; i < expected.Length; i++)
                {
                    if (!string.Equals(r.GetName(i), expected[i], StringComparison.Ordinal))
                    {
                        return false;
                    }
                }

                return true;
            }

            private static (string[] Actual, int[] Ordinals) Ordinals(DbDataReader r, string projection, string[] columns)
            {
                // Each name read once: on some providers GetName is a native call.
                var actual = new string[r.FieldCount];
                for (var i = 0; i < actual.Length; i++)
                {
                    actual[i] = r.GetName(i);
                }

                var ordinals = new int[columns.Length];
                System.Collections.Generic.List<string>? missing = null;
                for (var c = 0; c < columns.Length; c++)
                {
                    ordinals[c] = -1;
                    for (var i = 0; i < actual.Length; i++)
                    {
                        if (!string.Equals(actual[i], columns[c], StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        if (ordinals[c] >= 0)
                        {
                            throw new InvalidOperationException($"{projection} reads column '{columns[c]}', which the result holds twice.");
                        }

                        ordinals[c] = i;
                    }

                    if (ordinals[c] < 0)
                    {
                        (missing ??= []).Add(columns[c]);
                    }
                }

                if (missing is not null)
                {
                    throw new InvalidOperationException(
                        $"{projection} reads {string.Join(", ", missing)}, which the result ({string.Join(", ", actual)}) does not have."
                    );
                }

                return (actual, ordinals);
            }

        """;

    internal static StringBuilder NewSourceBuilder()
    {
        var sb = new StringBuilder();
        GeneratorText.AutoGeneratedHeader(sb);
        sb.AppendLine("using System;");
        sb.AppendLine("using System.Data.Common;");
        sb.AppendLine("using System.Globalization;");
        sb.AppendLine("using Acta;");
        sb.AppendLine();
        return sb;
    }

    internal static void AppendNamespace(StringBuilder sb, string namespaceName)
    {
        if (!string.IsNullOrEmpty(namespaceName))
        {
            sb.AppendLine($"namespace {namespaceName};");
            sb.AppendLine();
        }
    }

    internal static void AppendBindMethod(StringBuilder sb, ProjectionInfo projection)
    {
        var columns = projection.Members.Select(static m => "\"" + m.Column + "\"");
        sb.AppendLine($"    internal static readonly string[] {projection.ColumnsName} = [{string.Join(", ", columns)}];");
        sb.AppendLine();
        sb.AppendLine($"    public static {projection.TypeFqn} {projection.MethodName}(DbDataReader r, int[] o, string? l) =>");

        if (projection.Members.Length == 0)
        {
            sb.AppendLine("        new();");
            sb.AppendLine();
            return;
        }

        sb.AppendLine("        new(");
        for (var i = 0; i < projection.Members.Length; i++)
        {
            var member = projection.Members[i];
            sb.Append($"            {GeneratorText.EscapeIdentifier(member.Name)}: {BindExpression(member, i)}");
            sb.AppendLine(i == projection.Members.Length - 1 ? "" : ",");
        }
        sb.AppendLine("        );");
        sb.AppendLine();
    }

    internal static void AppendResolverMethod(StringBuilder sb, ImmutableArray<ProjectionInfo> projections)
    {
        sb.AppendLine($"    internal static void {ResolverMethodName}<T>(ref Func<DbDataReader, T>? read, string? ledger)");
        sb.AppendLine("    {");
        sb.AppendLine("        if (read is not null)");
        sb.AppendLine("        {");
        sb.AppendLine("            return;");
        sb.AppendLine("        }");
        sb.AppendLine();

        foreach (var projection in projections)
        {
            var binder = projection.ByName
                ? $"ByName<{projection.TypeFqn}>(\"{projection.TypeName}\", {projection.ColumnsName}, "
                : $"ByPosition<{projection.TypeFqn}>({projection.ColumnsName}.Length, ";
            sb.AppendLine($"        if (typeof(T) == typeof({projection.TypeFqn}))");
            sb.AppendLine("        {");
            sb.AppendLine(
                $"            read = (Func<DbDataReader, T>)(object)global::Acta.DbProjectionResolver.{binder}{projection.MethodName}, ledger);"
            );
            sb.AppendLine("            return;");
            sb.AppendLine("        }");
            sb.AppendLine();
        }

        sb.AppendLine("    }");
        sb.AppendLine();
    }

    /// <summary><paramref name="column"/> indexes the projection's column list; <c>o[column]</c> is that column's reader ordinal.</summary>
    internal static string BindExpression(ProjectionMemberInfo member, int column)
    {
        var ord = "o[" + column.ToString(CultureInfo.InvariantCulture) + "]";
        var typed = BindTypedExpression(member, ord);
        return member.IsNullable ? "r.IsDBNull(" + ord + ") ? null : " + typed : typed;
    }

    internal static string BindTypedExpression(ProjectionMemberInfo member, string ord)
    {
        var readExpr = member.Kind switch
        {
            ProjectionMemberKind.Boolean => "r.GetBooleanCell(" + ord + ")",
            ProjectionMemberKind.Byte => "r.GetByteFromNumeric(" + ord + ")",
            ProjectionMemberKind.Int32 => "r.GetInt32Cell(" + ord + ")",
            ProjectionMemberKind.Int64 => "r.GetInt64Cell(" + ord + ")",
            ProjectionMemberKind.Guid => "r.GetGuid(" + ord + ")",
            ProjectionMemberKind.Ref => "new " + member.RefTypeFqn + "(r.GetGuid(" + ord + "), l)",
            ProjectionMemberKind.UtcInstant => "r.GetDateTimeUtc(" + ord + ")",
            ProjectionMemberKind.String => "r.GetString(" + ord + ")",
            ProjectionMemberKind.Bytes => "(byte[])r.GetValue(" + ord + ")",
            ProjectionMemberKind.ReadOnlyMemoryBytes => "(byte[])r.GetValue(" + ord + ")",
            _ => throw new InvalidOperationException($"Unsupported projection member kind {member.Kind}."),
        };

        if (member.DecoderFqn is not null)
        {
            return member.DecoderFqn + ".FromId(" + readExpr + ")";
        }

        return member.EnumTypeFqn is null ? readExpr : "(" + member.EnumTypeFqn + ")" + readExpr;
    }

    internal static string HintPart(string value) => string.IsNullOrEmpty(value) ? "Global" : GeneratorText.Sanitize(value);
}
