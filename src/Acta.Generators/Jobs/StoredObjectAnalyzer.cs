using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Acta.Generators;

/// <summary>
/// ACTA0163: a <c>RunStepAsync</c>, <c>RunDbStepAsync</c> or <c>GetOrSetVariableAsync</c> whose stored type, written out
/// or inferred, is <c>object</c> or <c>dynamic</c>. By default the serializer reads such a value back as a
/// <c>JsonElement</c>, not as the type it was stored from. Only the stored type itself is judged: one that holds an
/// <c>object</c>, and a type parameter, are left alone.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
internal sealed class StoredObjectAnalyzer : DiagnosticAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => ImmutableArray.Create(ManifestDiagnostics.StoredObject);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            var jobContext = start.Compilation.GetTypeByMetadataName(ActaManifestGenerator.JobContextMetadataName);
            if (jobContext is not null)
            {
                start.RegisterOperationAction(op => Analyze(op, jobContext), OperationKind.Invocation);
            }
        });
    }

    private static void Analyze(OperationAnalysisContext context, INamedTypeSymbol jobContext)
    {
        var call = (IInvocationOperation)context.Operation;
        var method = call.TargetMethod;
        if (
            method.Name is not ("RunStepAsync" or "RunDbStepAsync" or "GetOrSetVariableAsync")
            || !SymbolEqualityComparer.Default.Equals(method.ContainingType, jobContext)
            || method.TypeArguments.FirstOrDefault() is not ({ SpecialType: SpecialType.System_Object } or { TypeKind: TypeKind.Dynamic })
        )
        {
            return;
        }

        var stored = method.TypeArguments[0];
        var what =
            method.Name == "GetOrSetVariableAsync"
                ? $"This variable is declared as {stored}. Its value is always read back from the stored JSON, by default as a "
                    + "JsonElement, and never as the object its factory made. "
                : $"This step's result is declared as {stored}. The attempt that runs the body gets the object the body made. "
                    + "After a retry or a wait the same call returns what is read from the stored JSON, by default a JsonElement, and a "
                    + "cast to the value's own type throws. ";
        context.ReportDiagnostic(
            Diagnostic.Create(
                ManifestDiagnostics.StoredObject,
                call.Syntax.GetLocation(),
                what + "Declare the type the value has, or JsonElement for JSON of any shape."
            )
        );
    }
}
