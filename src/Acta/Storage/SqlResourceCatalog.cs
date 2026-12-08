using System.Collections.Concurrent;
using System.Reflection;

namespace Acta;

/// <summary>
/// Catalog of one dialect's inline SQL from its provider's <c>Operations.bundle</c>, addressed by unique stem.
/// Migrations, routines, and views are excluded; lookups never fall back across dialects. Rendered text substitutes
/// <c>{{schema}}</c> (<see cref="SchemaQualifier"/>) and <c>{{now}}</c> and caches per stem for the process lifetime.
/// </summary>
internal sealed class SqlResourceCatalog
{
    private static readonly ConcurrentDictionary<Assembly, IReadOnlyList<(string LogicalName, string Content)>> Bundles = new();

    private readonly string _dialect;
    private readonly string? _schema;
    private readonly string? _table;
    private readonly Dictionary<string, (string LogicalName, string Content)> _resources = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _rendered = new(StringComparer.Ordinal);

    public SqlResourceCatalog(Assembly assembly, string dialect, string? schema, string? table = null)
    {
        _dialect = dialect;
        _schema = schema;
        _table = table;
        var bundleName = assembly.GetName().Name + SqlResourceBundle.OperationsSuffix;
        var entries = Bundles.GetOrAdd(assembly, static (a, name) => SqlResourceBundle.Read(a, name), bundleName);
        var suffix = "." + dialect + ".sql";
        foreach (var entry in entries)
        {
            if (!entry.LogicalName.EndsWith(suffix, StringComparison.Ordinal))
            {
                continue;
            }

            var name = entry.LogicalName[..^suffix.Length];
            var stem = name[(name.LastIndexOf('.') + 1)..];
            if (!_resources.TryAdd(stem, entry))
            {
                throw new InvalidOperationException(
                    $"The {dialect} SQL has two files with the stem '{stem}': '{_resources[stem].LogicalName}' and '{entry.LogicalName}'."
                );
            }
        }
    }

    /// <summary>The dialect whose files this catalog loads: <c>pg</c>, <c>mssql</c>, or <c>sqlite</c>.</summary>
    public string DialectToken => _dialect;

    /// <summary>Rendered SQL for a stem such as <c>GetOverview</c>.</summary>
    public string Load(string stem) => _rendered.GetOrAdd(stem, Render);

    /// <summary>A command with a file for this dialect runs as that text; one without runs as the routine a migration installed.</summary>
    public StoreExecutionKind Resolve(StoreCommand command) =>
        _resources.ContainsKey(command.Operation) ? StoreExecutionKind.Inline : StoreExecutionKind.Routine;

    private string Render(string stem)
    {
        if (!_resources.TryGetValue(stem, out var entry))
        {
            throw new InvalidOperationException($"The {_dialect} SQL has no file for '{stem}'.");
        }

        // {{table}} and {{table_ref}} are substituted only for an outbox catalog, the relay source's or the
        // outbox install's, whose commands target a producer-owned table whose name is configurable; ledger
        // resources never use them. {{table_ref}} is the DML table reference: schema-qualified when a schema override is
        // supplied, otherwise the bare table so the database default schema (the login default on SQL
        // Server, the search_path first match on PostgreSQL) resolves it.
        var table = _table ?? "acta_outbox";
        // The single home of the outbox schema/table concatenation (also validates the identifiers,
        // already-validated upstream so it never throws here for a ledger catalog).
        var tableRef = OutboxIdentifier.Qualify(table, _schema);
        // An outbox catalog may carry no schema, and its SQL names none: the token is a ledger resource's.
        return (_schema is null ? entry.Content : SchemaQualifier.Render(entry.Content, _dialect, _schema))
            .Replace("{{table_ref}}", tableRef, StringComparison.Ordinal)
            .Replace("{{table}}", table, StringComparison.Ordinal)
            .Replace("{{now}}", "CAST(unixepoch('now', 'subsec') * 1000 AS INTEGER)", StringComparison.Ordinal);
    }
}
