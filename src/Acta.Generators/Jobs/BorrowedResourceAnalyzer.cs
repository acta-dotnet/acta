using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Acta.Generators;

/// <summary>
/// ACTA0164: a <c>using</c> or <c>await using</c> on what a step answers, its connection, its transaction or a
/// context. The step disposes them once it has written its record and committed, so a dispose by the body ends the
/// transaction before that and fails the step. Only the declaration that takes the answer is judged: one handed on to
/// another method is not followed.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
internal sealed class BorrowedResourceAnalyzer : DiagnosticAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        ImmutableArray.Create(ManifestDiagnostics.BorrowedResource);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            if (start.Compilation.GetTypeByMetadataName("Acta.StepContext") is { } step)
            {
                start.RegisterOperationAction(op => Analyze(op, step), OperationKind.UsingDeclaration, OperationKind.Using);
            }
        });
    }

    private static void Analyze(OperationAnalysisContext context, INamedTypeSymbol step)
    {
        var resources = context.Operation switch
        {
            IUsingDeclarationOperation declaration => declaration.DeclarationGroup,
            IUsingOperation statement => statement.Resources,
            _ => null,
        };
        var taken = resources is IVariableDeclarationGroupOperation group
            ? group.Declarations.SelectMany(d => d.Declarators).Select(d => d.Initializer?.Value)
            : new[] { resources };
        foreach (var value in taken)
        {
            if (Asked(value, step, context.Compilation) is { } ask)
            {
                var message =
                    $"The step disposes what step.{ask} answers, once it has committed. A using here disposes it first and fails "
                    + "the step: remove the using.";
                context.ReportDiagnostic(Diagnostic.Create(ManifestDiagnostics.BorrowedResource, value!.Syntax.GetLocation(), message));
            }
        }
    }

    /// <summary>
    /// The name of the step's ask whose awaited answer <paramref name="value"/> is, itself or through a local it was
    /// kept in, or null. The task of an ask that is not awaited is no answer.
    /// </summary>
    private static string? Asked(IOperation? value, INamedTypeSymbol step, Compilation compilation)
    {
        var awaited = false;
        while (true)
        {
            switch (value)
            {
                case IConversionOperation conversion:
                    value = conversion.Operand;
                    continue;
                case IParenthesizedOperation parenthesized:
                    value = parenthesized.Operand;
                    continue;
                case IAwaitOperation awaiting:
                    awaited = true;
                    value = awaiting.Operation;
                    continue;
                case IInvocationOperation { TargetMethod.Name: "ConfigureAwait" or "WaitAsync", Instance: { } task } wrapper
                    when SymbolEqualityComparer.Default.Equals(
                        wrapper.TargetMethod.ContainingType.OriginalDefinition,
                        compilation.GetTypeByMetadataName("System.Threading.Tasks.Task`1")
                    ):
                    value = task;
                    continue;
                case ILocalReferenceOperation { Local.DeclaringSyntaxReferences: { Length: 1 } declared } local
                    when local.SemanticModel?.GetOperation(declared[0].GetSyntax()) is IVariableDeclaratorOperation declarator
                        && Unchanged(local, declarator):
                    value = declarator.Initializer?.Value;
                    continue;
            }

            break;
        }

        if (!awaited || value is not IInvocationOperation { TargetMethod: var method })
        {
            return null;
        }

        var declaring = (method.ReducedFrom ?? method).ContainingType;
        return method.Name switch
        {
            "GetDbConnectionAsync" or "GetDbTransactionAsync" when SymbolEqualityComparer.Default.Equals(declaring, step) => method.Name,
            "GetDbContextAsync"
                when SymbolEqualityComparer.Default.Equals(
                    declaring,
                    compilation.GetTypeByMetadataName("Acta.EntityFrameworkCore.StepContextExtensions")
                ) => method.Name,
            _ => null,
        };
    }

    /// <summary>Follow an initializer only when no intervening statement could have replaced its value.</summary>
    private static bool Unchanged(ILocalReferenceOperation local, IVariableDeclaratorOperation declaration)
    {
        if (
            declaration.Syntax.FirstAncestorOrSelf<LocalDeclarationStatementSyntax>() is not { Parent: BlockSyntax block } start
            || local.Syntax.FirstAncestorOrSelf<StatementSyntax>() is not { } end
            || end.Parent != block
        )
        {
            return false;
        }
        var first = block.Statements.IndexOf(start) + 1;
        var last = block.Statements.IndexOf(end);
        return first <= last
            && local.SemanticModel!.AnalyzeDataFlow(block.Statements[first], end) is { Succeeded: true } flow
            && !flow.WrittenInside.Contains(local.Local, SymbolEqualityComparer.Default);
    }
}
