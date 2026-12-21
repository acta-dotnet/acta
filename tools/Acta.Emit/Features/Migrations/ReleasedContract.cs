using System.Text.Json;
using System.Text.RegularExpressions;
using Acta.Emit.Shared;
using Acta.Emit.Shared.Model;
using Acta.Emit.Shared.Sql;

namespace Acta.Emit.Features.Migrations;

/// <summary>
/// What the releases so far have shipped, as far as a worker of an earlier release depends on it: each provider's
/// migrations by content hash, each table's key, columns and indexes, each routine's header by dialect, and each SQL
/// Server table type. <see cref="Violations"/> names what a later contract takes away or changes, so the committed
/// file only grows. Every later release compares its tree with the file an earlier release tag holds, so the form of
/// a recorded value never changes either.
/// </summary>
internal sealed partial record ReleasedContract(
    IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> Migrations,
    IReadOnlyList<ReleasedTable> Tables,
    IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> Routines,
    IReadOnlyDictionary<string, string> TableTypes
)
{
    /// <summary>The file's path from the repository root, as git names it.</summary>
    internal const string RepoPath = "src/Acta.SchemaModel/schema-released.json";

    /// <summary>A release that shipped nothing: what a tag older than the file is read as, before its migrations are added.</summary>
    internal static ReleasedContract Empty { get; } =
        new(
            new Dictionary<string, IReadOnlyDictionary<string, string>>(),
            [],
            new Dictionary<string, IReadOnlyDictionary<string, string>>(),
            new Dictionary<string, string>()
        );

    internal static string PathIn(string repoRoot) => Path.Combine([repoRoot, .. RepoPath.Split('/')]);

    internal static ReleasedContract Capture(SchemaModel model, IReadOnlyDictionary<string, DialectObjects> objects, string repoRoot)
    {
        var tables = model
            .Entities.OrderBy(e => e.TableName, StringComparer.Ordinal)
            .Select(e => new ReleasedTable(
                e.TableName,
                SchemaSnapshot.PrimaryKeySignature(e),
                [
                    .. e.Columns.Select(c => new ReleasedColumn(
                        c.Name,
                        WithoutStorageSettings(SchemaSnapshot.ColumnSignature(c)),
                        c.NeedsValue
                    )),
                ],
                [
                    .. e
                        .Indexes.OrderBy(i => i.Name, StringComparer.Ordinal)
                        .Select(i => new ReleasedIndex(
                            i.Name,
                            WithoutStorageSettings(SchemaSnapshot.IndexSignature(i)),
                            [.. ProviderCatalog.All.Where(p => p.Dialect.IncludesIndex(e, i)).Select(p => p.Token)]
                        )),
                ]
            ))
            .ToList();

        var migrations = new SortedDictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal);
        var routines = new SortedDictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal);
        var tableTypes = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var provider in ProviderCatalog.All)
        {
            migrations[provider.Token] = Sorted(
                MigrationFiles
                    .Stems(repoRoot, provider.Token)
                    .Select(stem => (stem, SqlObject.HashOf(File.ReadAllText(MigrationFiles.PathFor(repoRoot, provider.Token, stem)))))
            );
            routines[provider.Token] = Sorted(objects[provider.Token].Routines.Select(HeaderOf));
            foreach (var (name, columns) in TableTypesIn(provider.Dialect.TrailingTypeDefinitions ?? ""))
            {
                tableTypes[name] = columns;
            }
        }

        return new ReleasedContract(migrations, tables, routines, tableTypes);
    }

    internal static ReleasedContract Load(string json) =>
        JsonSerializer.Deserialize(json, SchemaSnapshotJsonContext.Default.ReleasedContract)
        ?? throw new InvalidOperationException("The released contract is empty.");

    internal string ToJson() => JsonSerializer.Serialize(this, SchemaSnapshotJsonContext.Default.ReleasedContract).ReplaceLineEndings("\n");

    /// <summary>Whether a release shipped a migration of this name, under any provider.</summary>
    internal bool HoldsMigration(string name) =>
        Migrations.Values.Any(stems => stems.Keys.Any(stem => MigrationFiles.NameOf(stem) == name));

    /// <summary>
    /// Each routine <paramref name="sql"/> creates, with its header: what stands between the name and the line that opens
    /// with <c>LANGUAGE</c> or <c>AS</c>, which is the parameters, and on PostgreSQL the result too. Layout and line
    /// comments are no part of it. A routine written any other way would go unread, so it throws.
    /// </summary>
    internal static IReadOnlyList<(string Name, string Header)> RoutineHeaders(string sql)
    {
        var routines = Routine().Matches(sql);
        if (routines.Count != RoutineStart().Count(sql))
        {
            throw new InvalidOperationException(
                "A routine is written CREATE OR REPLACE FUNCTION or CREATE OR ALTER PROCEDURE {{schema}}.name, "
                    + "and its parameters and result end at a line that opens with LANGUAGE or AS."
            );
        }

        return [.. routines.Select(m => (m.Groups["name"].Value, InOneForm(m.Groups["header"].Value)))];
    }

    /// <summary>
    /// What <paramref name="later"/> takes away or changes that <paramref name="earlier"/> released, one sentence each;
    /// empty when a worker of the earlier release runs on the later database.
    /// </summary>
    internal static IReadOnlyList<string> Violations(ReleasedContract earlier, ReleasedContract later)
    {
        var found = new List<string>();
        foreach (var (provider, released) in earlier.Migrations)
        {
            found.AddRange(
                Lost(
                    released,
                    later.Migrations.GetValueOrDefault(provider),
                    stem => $"{provider}: the released migration {stem} is gone.",
                    stem => $"{provider}: the released migration {stem} was edited. A change ships as a new migration."
                )
            );
        }

        var tables = later.Tables.ToDictionary(t => t.Table, StringComparer.Ordinal);
        foreach (var released in earlier.Tables)
        {
            if (!tables.TryGetValue(released.Table, out var table))
            {
                found.Add($"{released.Table}: the released table is gone.");
                continue;
            }

            if (table.PrimaryKey != released.PrimaryKey)
            {
                found.Add($"{released.Table}: the primary key changed.");
            }

            found.AddRange(
                Lost(
                    released.Columns.ToDictionary(c => c.Name, c => c.Signature, StringComparer.Ordinal),
                    table.Columns.ToDictionary(c => c.Name, c => c.Signature, StringComparer.Ordinal),
                    column => $"{released.Table}.{column}: the released column is gone.",
                    column => $"{released.Table}.{column}: the released column's type, size, nullability or default changed."
                )
            );

            var releasedColumns = released.Columns.Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
            found.AddRange(
                table
                    .Columns.Where(c => c.NeedsValue && !releasedColumns.Contains(c.Name))
                    .Select(c =>
                        $"{released.Table}.{c.Name}: a new column on a released table is NOT NULL with no default, "
                        + "so an earlier release's insert fails."
                    )
            );

            var indexes = table.Indexes.ToDictionary(i => i.Name, StringComparer.Ordinal);
            foreach (var index in released.Indexes)
            {
                var now = indexes.GetValueOrDefault(index.Name);
                var gone = index.Providers.Except(now?.Providers ?? []).ToList();
                if (gone.Count > 0)
                {
                    found.Add(
                        $"{released.Table}.{index.Name}: the released index is gone on {string.Join(", ", gone)}, "
                            + "and earlier statements name it."
                    );
                }
                else if (now is not null && now.Signature != index.Signature && !StillServes(index.Signature, now.Signature))
                {
                    found.Add(
                        $"{released.Table}.{index.Name}: the released index changed in what earlier statements rest on: "
                            + "whether it is unique, its filter, or its key columns."
                    );
                }
            }
        }

        foreach (var (dialect, released) in earlier.Routines)
        {
            found.AddRange(
                Lost(
                    released,
                    later.Routines.GetValueOrDefault(dialect),
                    name => $"{dialect} {name}: the released routine is gone.",
                    name =>
                        $"{dialect} {name}: the released routine's parameters or result changed. "
                        + "Another shape ships under a new name beside it."
                )
            );
        }

        found.AddRange(
            Lost(
                earlier.TableTypes,
                later.TableTypes,
                name => $"mssql {name}: the released table type is gone.",
                name => $"mssql {name}: the released table type changed."
            )
        );
        return found;
    }

    /// <summary>One sentence for each released entry that <paramref name="later"/> lacks or holds under another value.</summary>
    private static IEnumerable<string> Lost(
        IReadOnlyDictionary<string, string> released,
        IReadOnlyDictionary<string, string>? later,
        Func<string, string> gone,
        Func<string, string> changed
    ) =>
        from entry in released
        let now = later?.GetValueOrDefault(entry.Key)
        where now != entry.Value
        select now is null ? gone(entry.Key) : changed(entry.Key);

    /// <summary>
    /// The header of the one routine a source file creates. The file's name is the routine's name everywhere else in the
    /// tool, so a file that creates no routine, a second one, or one under another name stops the capture.
    /// </summary>
    private static (string Name, string Header) HeaderOf(SqlObject routine) =>
        RoutineHeaders(routine.Statement) is [var only] && only.Name == routine.Name
            ? only
            : throw new InvalidOperationException($"The routine file of {routine.Name} must create one routine, under that name.");

    private static IEnumerable<(string Name, string Columns)> TableTypesIn(string sql)
    {
        var types = TableType().Matches(sql);
        if (types.Count != TableTypeStart().Count(sql))
        {
            throw new InvalidOperationException("A table type must be written as CREATE TYPE {{schema}}.name AS TABLE ( ... );');");
        }

        return types.Select(m => (m.Groups["name"].Value, InOneForm(m.Groups["columns"].Value)));
    }

    /// <summary>A declaration without its line comments and its layout, so neither is part of what is compared.</summary>
    private static string InOneForm(string declaration) =>
        AroundPunctuation().Replace(Whitespace().Replace(LineComment().Replace(declaration, ""), " "), "$1").Trim();

    /// <summary>
    /// Whether a changed index still serves an earlier release's statements. They name an index in a hint, on SQL
    /// Server with the key columns they seek on, and a unique one in a conflict clause by its key columns and filter.
    /// So it stays unique or not, under its filter and its key columns, and one that is not unique may take more key
    /// columns after them. Included columns and sort order are free. A signature that cannot be read is a change.
    /// </summary>
    private static bool StillServes(string released, string now)
    {
        var (was, kept) = (IndexParts().Match(released), IndexParts().Match(now));
        bool Same(string part) => was.Groups[part].Value == kept.Groups[part].Value;
        return was.Success
            && kept.Success
            && Same("unique")
            && Same("filter")
            && (
                Same("cols")
                || (released[0] == 'I' && kept.Groups["cols"].Value.StartsWith(was.Groups["cols"].Value + ",", StringComparison.Ordinal))
            );
    }

    /// <summary>A signature without the settings no statement depends on, which a release may tune.</summary>
    private static string WithoutStorageSettings(string signature) => StorageSetting().Replace(signature, "");

    private static SortedDictionary<string, string> Sorted(IEnumerable<(string Key, string Value)> pairs) =>
        new(pairs.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal), StringComparer.Ordinal);

    [GeneratedRegex(
        @"^CREATE OR (?:REPLACE|ALTER) (?:FUNCTION|PROCEDURE) \{\{schema\}\}\.(?<name>\w+)(?<header>[\s\S]*?)^(?:LANGUAGE|AS)\b",
        RegexOptions.Multiline | RegexOptions.CultureInvariant
    )]
    private static partial Regex Routine();

    [GeneratedRegex(
        @"^[ \t]*CREATE\b[^\n]*\b(?:FUNCTION|PROC|PROCEDURE)\b",
        RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    )]
    private static partial Regex RoutineStart();

    [GeneratedRegex(@"CREATE TYPE \{\{schema\}\}\.(?<name>\w+) AS TABLE \((?<columns>[\s\S]*?)\);'\);", RegexOptions.CultureInvariant)]
    private static partial Regex TableType();

    [GeneratedRegex(@"CREATE\s+TYPE\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TableTypeStart();

    [GeneratedRegex(@"--[^\n]*", RegexOptions.CultureInvariant)]
    private static partial Regex LineComment();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex Whitespace();

    [GeneratedRegex(@" ?([(),]) ?", RegexOptions.CultureInvariant)]
    private static partial Regex AroundPunctuation();

    [GeneratedRegex(@"\|(?:identityCache|mssqlFillFactor)=\d+", RegexOptions.CultureInvariant)]
    private static partial Regex StorageSetting();

    [GeneratedRegex(
        @"^(?<unique>[UI])\|cols=(?<cols>[^|]*)\|inc=[^|]*\|desc=[^|]*\|filter=(?<filter>.*?)(?:\|omitWhenPkLeads=True)?(?:\|dialects=[^|]*)?$",
        RegexOptions.CultureInvariant
    )]
    private static partial Regex IndexParts();
}

/// <summary>A released table as an earlier release's statements depend on it.</summary>
internal sealed record ReleasedTable(
    string Table,
    string PrimaryKey,
    IReadOnlyList<ReleasedColumn> Columns,
    IReadOnlyList<ReleasedIndex> Indexes
);

/// <summary>
/// A released column under the signature <see cref="SchemaSnapshot"/> gives it. <paramref name="NeedsValue"/> marks one
/// that is NOT NULL with no default, which every insert must fill.
/// </summary>
internal sealed record ReleasedColumn(string Name, string Signature, bool NeedsValue);

/// <summary>A released index under its <see cref="SchemaSnapshot"/> signature, with the providers whose databases hold it.</summary>
internal sealed record ReleasedIndex(string Name, string Signature, IReadOnlyList<string> Providers);
