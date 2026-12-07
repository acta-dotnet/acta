using System.Text.Json;
using System.Text.RegularExpressions;
using Acta.Tests.Architecture;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace Acta.Tests.Architecture;

/// <summary>
/// Mechanical enforcement of the production comment-style policy across <c>src/</c>: no stale-marker tokens,
/// ASCII-only comment text, no comment narrating history, no <c>&lt;remarks&gt;</c> on internal types, no
/// <c>//</c> comments on public/internal/protected declarations (use <c>///</c> XML docs), and XML doc blocks
/// within eight lines across the core and SQL providers.
/// </summary>
public sealed partial class CommentStyleTests
{
    /// <summary>
    /// Core runtime and durable SQL providers held to the eight-line XML doc block ceiling.
    /// All other comment-style checks apply across every project under <c>src/</c>.
    /// </summary>
    private static readonly string[] CoreXmlDocLengthRoots = ["src/Acta", "src/Acta.SqlServer", "src/Acta.Postgres", "src/Acta.Sqlite"];

    private const int MaxXmlDocBlockLines = 8;

    private sealed record StaleMarker(string Name, Regex Match)
    {
        public IEnumerable<string> Violations(IEnumerable<string> files, string repoRoot) =>
            files.Where(f => Match.IsMatch(File.ReadAllText(f))).Select(f => RelativeTo(repoRoot, f));
    }

    private static readonly StaleMarker[] StaleMarkers =
    [
        new("stub", MyRegex()),
        new("placeholder", new Regex(@"\bplaceholder\b", RegexOptions.Compiled | RegexOptions.IgnoreCase)),
        new("future", new Regex(@"\bfuture\b", RegexOptions.Compiled | RegexOptions.IgnoreCase)),
        new("TODO", new Regex(@"\bTODO\b", RegexOptions.Compiled)),
        new("not yet", new Regex(@"\bnot\s+yet\b", RegexOptions.Compiled | RegexOptions.IgnoreCase)),
        new("design only", new Regex(@"\bdesign\s+only\b", RegexOptions.Compiled | RegexOptions.IgnoreCase)),
        new("deferred no-op", new Regex(@"\bdeferred\s+no-op\b", RegexOptions.Compiled | RegexOptions.IgnoreCase)),
        new("deferred surface", new Regex(@"\bdeferred\s+surface\b", RegexOptions.Compiled | RegexOptions.IgnoreCase)),
        new("pre-implementation", new Regex(@"\bpre-implementation\b", RegexOptions.Compiled | RegexOptions.IgnoreCase)),
    ];

    [Fact]
    public void Production_source_contains_no_stale_markers()
    {
        var repoRoot = ResolveRepoRoot();
        var files = EnumerateProductionFiles(repoRoot).ToList();

        var failures = new List<string>();
        foreach (var marker in StaleMarkers)
        {
            foreach (var path in marker.Violations(files, repoRoot))
            {
                failures.Add($"{path}: stale marker '{marker.Name}'");
            }
        }

        AssertClean(
            failures,
            "production source contains stale markers banned in shipping packages. "
                + "For each hit: delete the comment if the code is obvious, rewrite it to describe current "
                + "behavior, or move it to docs/ideas/ if it describes future work."
        );
    }

    [Fact]
    public void Production_comments_are_plain_ascii()
    {
        var repoRoot = ResolveRepoRoot();
        var failures = new List<string>();

        foreach (var path in EnumerateProductionFiles(repoRoot))
        {
            var relative = RelativeTo(repoRoot, path);
            foreach (var (lineNumber, text) in CommentLines(path))
            {
                var offending = text.FirstOrDefault(c => c > 0x7F);
                if (offending != default)
                {
                    failures.Add($"{relative}({lineNumber}): non-ASCII character 'U+{(int)offending:X4}' in comment text");
                }
            }
        }

        AssertClean(
            failures,
            "comments must be plain ASCII (no emoji, arrows, em dashes, unicode math, " + "smart quotes). Rewrite the symbol in words."
        );
    }

    // A wire record's param lines are its members' descriptions in the HTTP contract, so they do not count; the rest of
    // its block does.
    [Fact]
    public void Production_xml_doc_blocks_stay_short()
    {
        var repoRoot = ResolveRepoRoot();
        var wireRecords = WireRecordNames(repoRoot);
        var oversized = new List<(string, string?)>();

        foreach (var path in EnumerateFiles(repoRoot, CoreXmlDocLengthRoots))
        {
            var lines = File.ReadAllLines(path);
            var start = -1;
            for (var i = 0; i <= lines.Length; i++)
            {
                if (i < lines.Length && lines[i].TrimStart().StartsWith("///", StringComparison.Ordinal))
                {
                    start = start < 0 ? i : start;
                    continue;
                }
                if (start >= 0 && CountedDocLines(lines[start..i], IsWireRecord(lines, i - 1, wireRecords)) > MaxXmlDocBlockLines)
                {
                    oversized.Add((Path.GetFileName(path), RelativeTo(repoRoot, path)));
                }
                start = -1;
            }
        }

        ArchitectureAssert.NoViolations(
            oversized,
            $"Keep each XML doc block within {MaxXmlDocBlockLines} lines: compress it to the invariants; a public summary is one plain sentence by default."
        );
    }

    /// <summary>A wire record is a record whose name the committed HTTP contract lists as a schema.</summary>
    private static HashSet<string> WireRecordNames(string repoRoot)
    {
        using var contract = JsonDocument.Parse(File.ReadAllText(Path.Combine(repoRoot, "docs", "reference", "openapi.json")));
        return [.. contract.RootElement.GetProperty("components").GetProperty("schemas").EnumerateObject().Select(schema => schema.Name)];
    }

    private static bool IsWireRecord(string[] lines, int lastDocLine, HashSet<string> wireRecords) =>
        FirstDeclarationAfterDocBlock(lines, lastDocLine) is { } declaration
        && RecordName().Match(declaration) is { Success: true } record
        && wireRecords.Contains(record.Groups["name"].Value);

    // A param element runs from its opening line to the line that closes it.
    private static int CountedDocLines(string[] block, bool wireRecord)
    {
        if (!wireRecord)
        {
            return block.Length;
        }

        var counted = 0;
        var inParam = false;
        foreach (var line in block)
        {
            inParam |= line.Contains("<param ", StringComparison.Ordinal);
            counted += inParam ? 0 : 1;
            inParam &= !line.Contains("</param>", StringComparison.Ordinal);
        }
        return counted;
    }

    // History belongs in commit messages: a comment states what the code cannot show, never which review, run, or
    // date produced it.
    [Fact]
    public void Production_comments_do_not_narrate_history()
    {
        var repoRoot = ResolveRepoRoot();
        var narrating = EnumerateProductionFiles(repoRoot)
            .SelectMany(path =>
                CommentLines(path)
                    .Select(line => Narration().Match(line.Text))
                    .Where(match => match.Success)
                    .Select(match => $"{RelativeTo(repoRoot, path)} ({match.Value})")
            );

        AssertClean(
            [.. narrating],
            "comments narrate history. Move the history into the commit message and keep the constraint it explains."
        );
    }

    [Fact]
    public void Internal_types_carry_no_remarks()
    {
        var repoRoot = ResolveRepoRoot();
        var failures = new List<string>();

        foreach (var path in EnumerateProductionFiles(repoRoot))
        {
            var relative = RelativeTo(repoRoot, path);
            var lines = File.ReadAllLines(path);
            for (var i = 0; i < lines.Length; i++)
            {
                if (
                    !lines[i].TrimStart().StartsWith("///", StringComparison.Ordinal)
                    || !lines[i].Contains("<remarks>", StringComparison.Ordinal)
                )
                {
                    continue;
                }
                var declaration = FirstDeclarationAfterDocBlock(lines, i);
                if (declaration is not null && IsInternalTypeDeclaration(declaration))
                {
                    failures.Add($"{relative}({i + 1}): <remarks> on an internal type");
                }
            }
        }

        AssertClean(failures, "an internal type carries <remarks>. Fold the text into the summary or delete it.");
    }

    [Fact]
    public void Public_and_internal_declarations_use_xml_docs_not_line_comments()
    {
        var repoRoot = ResolveRepoRoot();
        var failures = new List<string>();

        var ct = TestContext.Current.CancellationToken;
        foreach (var path in EnumerateProductionFiles(repoRoot))
        {
            var relative = RelativeTo(repoRoot, path);
            var root = CSharpSyntaxTree.ParseText(File.ReadAllText(path), path: path, cancellationToken: ct).GetCompilationUnitRoot(ct);
            foreach (var member in root.DescendantNodes().OfType<MemberDeclarationSyntax>())
            {
                var mods = member.Modifiers;
                if (!mods.Any(SyntaxKind.PublicKeyword) && !mods.Any(SyntaxKind.InternalKeyword) && !mods.Any(SyntaxKind.ProtectedKeyword))
                {
                    continue;
                }

                // Check leading trivia directly on the first modifier token: attribute-list comments stay exempt per CONTRIBUTING.md (CS1587).
                var firstModifier = mods[0];
                foreach (var trivia in firstModifier.LeadingTrivia)
                {
                    if (trivia.IsKind(SyntaxKind.SingleLineCommentTrivia))
                    {
                        var line = trivia.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                        failures.Add($"{relative}({line}): // comment on declaration ({firstModifier.ValueText}); use /// XML doc");
                        break;
                    }
                }
            }
        }

        AssertClean(
            failures,
            "public, internal, and protected declarations use /// XML doc comments, not // line comments (CONTRIBUTING.md)."
        );
    }

    private static void AssertClean(List<string> failures, string message)
    {
        if (failures.Count > 0)
        {
            Assert.Fail($"Comment-style violation: {message}\n\n{string.Join("\n", failures)}");
        }
    }

    /// <summary>
    /// Yields the text of full-line comments (lines whose first token is <c>//</c> or <c>///</c>),
    /// keeping line numbers. Inline trailing comments and string literals are not scanned, so a
    /// URL inside a string can never false-positive.
    /// </summary>
    private static IEnumerable<(int LineNumber, string Text)> CommentLines(string path)
    {
        var lines = File.ReadAllLines(path);
        for (var i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].TrimStart();
            if (trimmed.StartsWith("//", StringComparison.Ordinal))
            {
                yield return (i + 1, trimmed);
            }
        }
    }

    private static string? FirstDeclarationAfterDocBlock(string[] lines, int docLineIndex)
    {
        for (var i = docLineIndex + 1; i < lines.Length; i++)
        {
            var trimmed = lines[i].TrimStart();
            if (trimmed.StartsWith("///", StringComparison.Ordinal) || trimmed.StartsWith('[') || trimmed.Length == 0)
            {
                continue;
            }
            return trimmed;
        }
        return null;
    }

    private static bool IsInternalTypeDeclaration(string declaration) =>
        declaration.StartsWith("internal", StringComparison.Ordinal)
        && (
            declaration.Contains(" class ")
            || declaration.Contains(" interface ")
            || declaration.Contains(" struct ")
            || declaration.Contains(" record ")
            || declaration.Contains(" enum ")
        );

    private static string Normalize(string path) => path.Replace('\\', '/');

    private static string RelativeTo(string repoRoot, string path) => Normalize(Path.GetRelativePath(repoRoot, path));

    private static IEnumerable<string> EnumerateProductionFiles(string repoRoot)
    {
        var srcDir = Path.Combine(repoRoot, "src");
        var roots = Directory.EnumerateDirectories(srcDir).Select(dir => "src/" + Path.GetFileName(dir));
        return EnumerateFiles(repoRoot, roots);
    }

    private static IEnumerable<string> EnumerateFiles(string repoRoot, IEnumerable<string> roots)
    {
        foreach (var root in roots)
        {
            var dir = Path.Combine(repoRoot, root);
            if (!Directory.Exists(dir))
            {
                continue;
            }
            foreach (var path in Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories))
            {
                var normalized = Normalize(path);
                if (
                    normalized.Contains("/obj/", StringComparison.Ordinal)
                    || normalized.Contains("/bin/", StringComparison.Ordinal)
                    || normalized.Contains("/DashboardApp/", StringComparison.Ordinal)
                )
                {
                    continue;
                }
                yield return path;
            }
        }
    }

    private static string ResolveRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Acta.slnx")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        throw new InvalidOperationException(
            "CommentStyleTests could not locate Acta.slnx marking the repo root from " + AppContext.BaseDirectory
        );
    }

    [GeneratedRegex(@"\bstub\b", RegexOptions.IgnoreCase | RegexOptions.Compiled, "sl-SI")]
    private static partial Regex MyRegex();

    [GeneratedRegex(@"\brecord\s+(?:struct\s+|class\s+)?(?<name>\w+)")]
    private static partial Regex RecordName();

    // A date, a release candidate, Codex, a reviewer or review finding, or a CI run.
    [GeneratedRegex(
        @"\b20\d\d-\d\d-\d\d\b|\brc\.\d+\b|\bCodex\b|\breviewers?\b|\breview findings?\b|\bCI runs?\b",
        RegexOptions.IgnoreCase
    )]
    private static partial Regex Narration();
}
