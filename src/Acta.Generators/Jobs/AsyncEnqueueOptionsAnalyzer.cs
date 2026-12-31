using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Acta.Generators;

[DiagnosticAnalyzer(LanguageNames.CSharp)]
internal sealed class AsyncEnqueueOptionsAnalyzer : DiagnosticAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        ImmutableArray.Create(ManifestDiagnostics.AsyncEnqueueOptions);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterOperationAction(Analyze, OperationKind.DelegateCreation);
    }

    private static void Analyze(OperationAnalysisContext context)
    {
        var creation = (IDelegateCreationOperation)context.Operation;
        if (
            creation.Target is IAnonymousFunctionOperation { Symbol.IsAsync: true } or IMethodReferenceOperation { Method.IsAsync: true }
            && creation.Type is INamedTypeSymbol { TypeArguments.Length: 1 } type
            && SymbolEqualityComparer.Default.Equals(type.OriginalDefinition, context.Compilation.GetTypeByMetadataName("System.Action`1"))
            && SymbolEqualityComparer.Default.Equals(
                type.TypeArguments[0],
                context.Compilation.GetTypeByMetadataName("Acta.JobEnqueueOptionsBuilder")
            )
        )
        {
            context.ReportDiagnostic(Diagnostic.Create(ManifestDiagnostics.AsyncEnqueueOptions, creation.Syntax.GetLocation()));
        }
    }
}
