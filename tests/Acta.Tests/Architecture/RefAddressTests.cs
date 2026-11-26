using System.Reflection;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace Acta.Tests.Architecture;

/// <summary>
/// On a named ledger every ref that leaves the engine is addressed to it, and every ref it stores is bare. A generated
/// projection addresses a ref member to the ledger name its resolve is given, so a row with a ref resolves with the
/// session's; a ref built by hand from a Guid alone is bare, which only the files below may want.
/// </summary>
public sealed class RefAddressTests
{
    // Each row resolved with no ledger name although it reads a ref, and why its refs print bare.
    private static readonly Dictionary<string, string> BareRows = new(StringComparer.Ordinal)
    {
        [nameof(ListQuarantinedOutboxItem)] = "read from a producer's outbox table, whose refs are in no ledger yet",
    };

    // Each file that builds a ref bare from a Guid, and why bare is right there.
    private static readonly Dictionary<string, string> BareFiles = new(StringComparer.Ordinal)
    {
        ["src/Acta/Domain/Alerts/AlertRef.cs"] = "Bare drops the address, and New mints an identity its caller binds or stamps",
        ["src/Acta/Domain/Jobs/JobRef.cs"] = "Bare drops the address, and New mints an identity its caller binds or stamps",
        ["src/Acta/Domain/Workers/WorkerRef.cs"] = "Bare drops the address, and New mints an identity its caller binds or stamps",
        ["src/Acta/Domain/Jobs/JobLookup.cs"] = "a lookup by a Guid finds the job by its stored ref",
        ["src/Acta/Engine/Alerting/AlertsJob.cs"] = "an automatic incident's deduplication key is stored",
        ["src/Acta/Engine/Outbox/OutboxRelay.cs"] = "an outbox row's ref is in no ledger yet, and its texts are stored",
        ["src/Acta.Postgres/PostgresOutboxStagingExtensions.cs"] = "a staged row's ref is in no ledger yet",
        ["src/Acta.SqlServer/SqlServerOutboxStagingExtensions.cs"] = "a staged row's ref is in no ledger yet",
        ["src/Acta.Sqlite/SqliteOutboxStagingExtensions.cs"] = "a staged row's ref is in no ledger yet",
    };

    private static readonly string[] RefTypes = [nameof(JobRef), nameof(WorkerRef), nameof(AlertRef)];

    [Fact]
    public void A_row_with_a_ref_member_resolves_with_the_ledger_name()
    {
        var rows = typeof(IJobs).Assembly.GetTypes().Where(type => type.DeclaringType is null).ToDictionary(type => type.Name);
        var violations = new List<(string, string?)>();
        var bareRows = new HashSet<string>(StringComparer.Ordinal);
        var calls = 0;
        foreach (var (path, relative) in ActaSourceFiles())
        {
            foreach (var call in Parse(path).OfType<InvocationExpressionSyntax>())
            {
                if (
                    call.Expression
                    is not MemberAccessExpressionSyntax
                    {
                        Expression: IdentifierNameSyntax { Identifier.ValueText: "DbProjectionResolver" },
                        Name: GenericNameSyntax { Identifier.ValueText: "Resolve" } resolve,
                    }
                )
                {
                    continue;
                }

                calls++;
                var row = resolve.TypeArgumentList.Arguments[0].ToString();
                var refs = RefMembers(rows[row]);
                if (
                    refs.Count == 0
                    || call.ArgumentList.Arguments is [{ Expression: var given }] && given.ToString() == "session.LedgerName"
                )
                {
                    continue;
                }

                if (BareRows.ContainsKey(row))
                {
                    bareRows.Add(row);
                    continue;
                }

                violations.Add(($"{relative}: Resolve<{row}>()", $"reads {string.Join(", ", refs)} with no ledger name"));
            }
        }

        Assert.True(calls > 80, $"only {calls} resolves found; the walk is broken.");
        violations.AddRange(
            BareRows.Keys.Except(bareRows).Select(row => ($"BareRows: {row}", (string?)"no longer resolved bare with a ref; drop it"))
        );
        ArchitectureAssert.NoViolations(
            violations,
            "Pass session.LedgerName to Resolve, so a named ledger's refs leave the engine addressed, or list the row in BareRows with why."
        );
    }

    [Fact]
    public void A_ref_is_built_bare_from_a_Guid_only_where_bare_is_right()
    {
        var violations = new List<(string, string?)>();
        var bareFiles = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (path, relative) in ShippedCode.SourceFiles("*.cs"))
        {
            foreach (var creation in Parse(path).OfType<BaseObjectCreationExpressionSyntax>())
            {
                var type = creation is ObjectCreationExpressionSyntax named ? named.Type : DeclaredType(creation);
                if (type is null || !NamesRef(type) || creation.ArgumentList?.Arguments.Count != 1)
                {
                    continue;
                }

                if (BareFiles.ContainsKey(relative))
                {
                    bareFiles.Add(relative);
                    continue;
                }

                var line = creation.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                violations.Add(($"{relative}:{line}", creation.ToString()));
            }
        }

        violations.AddRange(
            BareFiles.Keys.Except(bareFiles).Select(file => ($"BareFiles: {file}", (string?)"builds no bare ref any more; drop it"))
        );
        ArchitectureAssert.NoViolations(
            violations,
            "Give a ref that leaves the engine the session's ledger name, or list the file in BareFiles with why bare is right."
        );
    }

    // The type a target-typed new(...) takes from the declaration it initializes or returns: a field, property, local or
    // parameter, or a method or property body, through a conditional's branches. A creation passed as an argument, which
    // only a semantic model could type, has none.
    private static TypeSyntax? DeclaredType(BaseObjectCreationExpressionSyntax creation)
    {
        Microsoft.CodeAnalysis.SyntaxNode node = creation;
        while (node.Parent is ConditionalExpressionSyntax or ParenthesizedExpressionSyntax)
        {
            node = node.Parent;
        }

        return node.Parent switch
        {
            EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration } } =>
                declaration.Type,
            EqualsValueClauseSyntax { Parent: PropertyDeclarationSyntax property } => property.Type,
            EqualsValueClauseSyntax { Parent: ParameterSyntax parameter } => parameter.Type,
            ArrowExpressionClauseSyntax or ReturnStatementSyntax => node.Ancestors()
                .TakeWhile(ancestor => ancestor is not AnonymousFunctionExpressionSyntax)
                .Select(ancestor =>
                    ancestor switch
                    {
                        MethodDeclarationSyntax method => method.ReturnType,
                        LocalFunctionStatementSyntax local => local.ReturnType,
                        BasePropertyDeclarationSyntax property => property.Type,
                        _ => null,
                    }
                )
                .FirstOrDefault(type => type is not null),
            _ => null,
        };
    }

    // Whether a type names a ref, as JobRef, AlertRef? or Task<WorkerRef> do.
    private static bool NamesRef(TypeSyntax type) =>
        type.DescendantNodesAndSelf().OfType<SimpleNameSyntax>().Any(name => RefTypes.Contains(name.Identifier.ValueText));

    // The constructor members the projection generator binds as refs: a struct built from a Guid and a ledger name.
    private static List<string> RefMembers(Type row) =>
        [
            .. row.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .Where(ctor => ctor.GetParameters() is not [var only] || only.ParameterType != row)
                .SelectMany(ctor => ctor.GetParameters())
                .Where(parameter => IsRef(Nullable.GetUnderlyingType(parameter.ParameterType) ?? parameter.ParameterType))
                .Select(parameter => parameter.Name!)
                .Distinct(StringComparer.Ordinal),
        ];

    private static bool IsRef(Type type) =>
        type.IsValueType
        && type.GetConstructor(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, [typeof(Guid), typeof(string)])
            is not null;

    private static IEnumerable<(string Path, string Relative)> ActaSourceFiles() =>
        ShippedCode.SourceFiles("*.cs").Where(file => file.Relative.StartsWith("src/Acta/", StringComparison.Ordinal));

    private static IEnumerable<Microsoft.CodeAnalysis.SyntaxNode> Parse(string path) =>
        CSharpSyntaxTree.ParseText(File.ReadAllText(path)).GetRoot().DescendantNodes();
}
