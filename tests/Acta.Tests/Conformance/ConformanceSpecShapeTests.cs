using System.Text.RegularExpressions;
using Acta.Tests.Conformance.Testing;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;
using Xunit.Sdk;

namespace Acta.Tests.Conformance;

/// <summary>
/// The HUMAN+++ lint: every contract reads as a thin, absorbable unit.
/// </summary>
public sealed partial class ConformanceSpecShapeTests
{
    private const int SentenceMaxChars = 160;
    private const int TitleMaxChars = 80;
    private const int GuaranteesMax = 16;

    /// <summary>
    /// Asserts every contract attribute stays within the thin-shape caps.
    /// </summary>
    [Fact]
    public void Every_contract_is_thin_and_absorbable()
    {
        var candidates = ConformanceSpecSources.All;
        var failures = new List<string>();

        foreach (var spec in candidates)
        {
            var a = spec.Contract;
            if (a is null)
            {
                continue;
            }

            void Fail(string why) => failures.Add($"{spec.Name}: {why}");

            if (a.Contract.Length > SentenceMaxChars)
            {
                Fail($"Contract > {SentenceMaxChars} chars ({a.Contract.Length}).");
            }
            if (a.Contract.Contains('\n') || a.Contract.Contains(';'))
            {
                Fail("Contract must be a single sentence (no newline/semicolon).");
            }
            if (a.Contract.Length > 0 && !a.Contract.TrimEnd().EndsWith('.'))
            {
                Fail("Contract must end with '.'.");
            }
            if (a.Title.Length > TitleMaxChars)
            {
                Fail($"Title > {TitleMaxChars} chars.");
            }

            var guarantees = spec.Guarantees;
            if (guarantees.Count is 0 or > GuaranteesMax)
            {
                Fail($"Guarantees must be 1..{GuaranteesMax} (was {guarantees.Count}).");
            }
            if (guarantees.Distinct().Count() != guarantees.Count)
            {
                Fail("Duplicate Guarantees (Fact DisplayName).");
            }
        }

        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    /// <summary>
    /// Every spec that creates or drops schemas or alters database settings inside the shared test database must
    /// belong to the non-parallel <c>schema-ddl</c> collection so CockroachDB's database-descriptor bumps and
    /// SQL Server's database-level locks never collide with concurrent specs.
    /// </summary>
    [Fact]
    public void Every_schema_ddl_spec_runs_in_the_non_parallel_schema_ddl_collection()
    {
        var ct = TestContext.Current.CancellationToken;
        var repoRoot = IntegrationConfig.FindRepoRoot();
        string[] projects =
        [
            "Acta.Tests.Conformance",
            "Acta.Tests.Conformance.Postgres",
            "Acta.Tests.Conformance.SqlServer",
            "Acta.Tests.Conformance.Sqlite",
        ];
        var violations = new List<string>();

        foreach (var project in projects)
        {
            var root = Path.Combine(repoRoot, "tests", project);
            foreach (var file in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
            {
                var relative = Path.GetRelativePath(root, file);
                if (
                    relative.StartsWith("bin" + Path.DirectorySeparatorChar)
                    || relative.StartsWith("obj" + Path.DirectorySeparatorChar)
                    || relative.StartsWith("Testing" + Path.DirectorySeparatorChar)
                )
                {
                    continue;
                }

                var tree = CSharpSyntaxTree.ParseText(File.ReadAllText(file), cancellationToken: ct);
                foreach (var type in tree.GetRoot(ct).DescendantNodes().OfType<ClassDeclarationSyntax>())
                {
                    if (!HasActiveFactOrTheory(type) || !MutatesSharedDatabaseSchemas(type))
                    {
                        continue;
                    }

                    if (!HasSchemaDdlCollection(type))
                    {
                        violations.Add($"{project}/{relative.Replace('\\', '/')}:{type.Identifier.ValueText}");
                    }
                }
            }
        }

        Assert.True(
            violations.Count == 0,
            "Specs that create/drop schemas or alter database settings in the shared test database must declare "
                + "[Collection(SchemaDdlAlone.Name)]:\n"
                + string.Join("\n", violations)
        );
    }

    /// <summary>Verifies the collection orderer puts the deadlock census strictly last and is wired at assembly level.</summary>
    [Fact]
    public void Deadlock_census_collection_orderer_places_census_last_and_is_wired()
    {
        var ct = TestContext.Current.CancellationToken;
        var orderer = new DeadlockCensusLastOrderer();
        StubTestCollection[] input =
        [
            new(DeadlockCensusLastOrderer.DeadlockCensusCollectionName),
            new("schema-ddl"),
            new("deploy-dry-run"),
            new("parallel-alpha"),
        ];

        var ordered = orderer.OrderTestCollections(input).Select(c => c.TestCollectionDisplayName).ToArray();
        Assert.Equal(["schema-ddl", "deploy-dry-run", "parallel-alpha", DeadlockCensusLastOrderer.DeadlockCensusCollectionName], ordered);

        var censusPath = Path.Combine(
            IntegrationConfig.FindRepoRoot(),
            "tests",
            "Acta.Tests.Conformance",
            "Scenarios",
            "DeadlockCensusSpec.cs"
        );
        var root = CSharpSyntaxTree.ParseText(File.ReadAllText(censusPath), cancellationToken: ct).GetRoot(ct);
        var wired = root.DescendantNodes()
            .OfType<AttributeListSyntax>()
            .Where(l => l.Target?.Identifier.ValueText == "assembly")
            .SelectMany(l => l.Attributes)
            .Any(a =>
                UnqualifiedAttributeName(a) is "TestCollectionOrderer" or "TestCollectionOrdererAttribute"
                && a.ArgumentList?.Arguments.Count == 1
                && a.ArgumentList.Arguments[0].Expression.ToString().Contains(nameof(DeadlockCensusLastOrderer), StringComparison.Ordinal)
            );
        Assert.True(wired, "DeadlockCensusSpec.cs must register [assembly: TestCollectionOrderer(typeof(DeadlockCensusLastOrderer))].");
    }

    private static bool HasActiveFactOrTheory(ClassDeclarationSyntax type) =>
        type
            .Members.OfType<MethodDeclarationSyntax>()
            .SelectMany(m => m.AttributeLists)
            .SelectMany(list => list.Attributes)
            .Any(a =>
                UnqualifiedAttributeName(a) is "Fact" or "FactAttribute" or "Theory" or "TheoryAttribute"
                && !(
                    a.ArgumentList?.Arguments.Any(arg =>
                        arg.NameEquals?.Name.Identifier.ValueText == "Explicit" && arg.Expression.ToString() == "true"
                    )
                    ?? false
                )
            );

    private static bool MutatesSharedDatabaseSchemas(ClassDeclarationSyntax type) =>
        CallsSharedSchemaHelper(type) || ContainsSchemaDdlLiteral(type);

    private static bool CallsSharedSchemaHelper(ClassDeclarationSyntax type) =>
        type.DescendantNodes()
            .OfType<InvocationExpressionSyntax>()
            .Any(inv =>
                InvokedMethodName(inv) is "CreateHistoryProbeAsync" or "ApplyMigrationsAsync" or "DropSchemaAsync" or "ResetSchemaAsync"
            )
        || type.DescendantNodes()
            .OfType<ObjectCreationExpressionSyntax>()
            .Any(obj => SimpleTypeName(obj.Type) is "DropSchemaHandler" or "EnsureMigrationsHandler");

    private static bool ContainsSchemaDdlLiteral(ClassDeclarationSyntax type) =>
        type.DescendantTokens()
            .Where(t =>
                (
                    t.IsKind(SyntaxKind.StringLiteralToken)
                    || t.IsKind(SyntaxKind.InterpolatedStringTextToken)
                    || t.IsKind(SyntaxKind.SingleLineRawStringLiteralToken)
                    || t.IsKind(SyntaxKind.MultiLineRawStringLiteralToken)
                )
                && t.Parent?.AncestorsAndSelf().OfType<AttributeSyntax>().Any() != true
            )
            .Any(t => SchemaDdlSql().IsMatch(t.ValueText));

    private static bool HasSchemaDdlCollection(ClassDeclarationSyntax type) =>
        type
            .AttributeLists.SelectMany(list => list.Attributes)
            .Any(a =>
                UnqualifiedAttributeName(a) is "Collection" or "CollectionAttribute"
                && a.ArgumentList?.Arguments.Count == 1
                && a.ArgumentList.Arguments[0].Expression.ToString() is var expr
                && (expr is "\"schema-ddl\"" or "SchemaDdlAlone.Name" || expr.EndsWith(".SchemaDdlAlone.Name", StringComparison.Ordinal))
            );

    private static string UnqualifiedAttributeName(AttributeSyntax attribute) =>
        attribute.Name switch
        {
            QualifiedNameSyntax q => q.Right.Identifier.ValueText,
            AliasQualifiedNameSyntax a => a.Name.Identifier.ValueText,
            IdentifierNameSyntax id => id.Identifier.ValueText,
            _ => attribute.Name.ToString(),
        };

    private static string? InvokedMethodName(InvocationExpressionSyntax invocation) =>
        invocation.Expression switch
        {
            MemberAccessExpressionSyntax m => m.Name.Identifier.ValueText,
            IdentifierNameSyntax id => id.Identifier.ValueText,
            _ => null,
        };

    private static string SimpleTypeName(TypeSyntax type) =>
        type switch
        {
            QualifiedNameSyntax q => q.Right.Identifier.ValueText,
            IdentifierNameSyntax id => id.Identifier.ValueText,
            _ => type.ToString(),
        };

    [GeneratedRegex(@"\b(?:CREATE|DROP)\s+SCHEMA\b|\bALTER\s+DATABASE\b", RegexOptions.IgnoreCase)]
    private static partial Regex SchemaDdlSql();

    private sealed class StubTestCollection(string displayName) : ITestCollection
    {
        public ITestAssembly TestAssembly => null!;

        public string? TestCollectionClassName => null;

        public string TestCollectionDisplayName => displayName;

        public IReadOnlyDictionary<string, IReadOnlyCollection<string>> Traits => new Dictionary<string, IReadOnlyCollection<string>>();

        public string UniqueID => displayName;
    }
}
