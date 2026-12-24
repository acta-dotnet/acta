using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Acta.Generators;

/// <summary>
/// ACTA0163: a <c>RunStepAsync</c>, <c>RunDbStepAsync</c> or <c>GetOrSetVariableAsync</c> whose stored type, written out
/// or inferred, is <c>object</c>, <c>dynamic</c> or a <c>JobHandle</c>. By default the serializer reads an object back as a
/// <c>JsonElement</c>, not as the type it was stored from, and a handle not at all, since its constructor takes the
/// <c>IJobs</c> it calls. Only the stored type itself is judged: one that holds such a value, and a type parameter, are
/// left alone.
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
            var jobHandle = start.Compilation.GetTypeByMetadataName("Acta.JobHandle");
            if (jobContext is not null)
            {
                start.RegisterOperationAction(op => Analyze(op, jobContext, jobHandle), OperationKind.Invocation);
            }
        });
    }

    private static void Analyze(OperationAnalysisContext context, INamedTypeSymbol jobContext, INamedTypeSymbol? jobHandle)
    {
        var call = (IInvocationOperation)context.Operation;
        var method = call.TargetMethod;
        if (
            method.Name is not ("RunStepAsync" or "RunDbStepAsync" or "GetOrSetVariableAsync")
            || !SymbolEqualityComparer.Default.Equals(method.ContainingType, jobContext)
            || method.TypeArguments.FirstOrDefault() is not { } stored
        )
        {
            return;
        }

        var isVariable = method.Name == "GetOrSetVariableAsync";
        // JobHandle<TResult> derives from JobHandle.
        var message =
            stored is { SpecialType: SpecialType.System_Object } or { TypeKind: TypeKind.Dynamic } ? Object(stored, isVariable)
            : GeneratorSymbols.IsOrDerives(stored, jobHandle) ? Handle(stored, isVariable)
            : null;
        if (message is not null)
        {
            context.ReportDiagnostic(Diagnostic.Create(ManifestDiagnostics.StoredObject, call.Syntax.GetLocation(), message));
        }
    }

    private static string Object(ITypeSymbol stored, bool isVariable) =>
        (
            isVariable
                ? $"This variable is declared as {stored}. Its value is always read back from the stored JSON, by default as a "
                    + "JsonElement, and never as the object its factory made. "
                : $"This step's result is declared as {stored}. The attempt that runs the body gets the object the body made. "
                    + "After a retry or a wait the same call returns what is read from the stored JSON, by default a JsonElement, and a "
                    + "cast to the value's own type throws. "
        ) + "Declare the type the value has, or JsonElement for JSON of any shape.";

    private static string Handle(ITypeSymbol stored, bool isVariable) =>
        isVariable
            ? $"This variable is declared as {stored}. A handle is stored and cannot be read back, so this call throws on every "
                + "execution. Store the handle's JobRef."
            : $"This step's result is declared as {stored}, as a body that is a lone enqueue makes it. A handle is stored and cannot "
                + "be read back, so the job fails at its next entry. Await the call in a body that returns nothing, or return the "
                + "handle's JobRef.";
}
