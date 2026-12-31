using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Acta.Generators;

/// <summary>ACTA0163 checks the same stored types at a call and at a job declaration.</summary>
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
            method.Name is not ("RunStepAsync" or "GetOrSetVariableAsync")
            || !SymbolEqualityComparer.Default.Equals(method.ContainingType, jobContext)
            || method.TypeArguments.FirstOrDefault() is not { } stored
        )
        {
            return;
        }

        var isVariable = method.Name == "GetOrSetVariableAsync";
        var message = Problem(stored, context.Compilation) switch
        {
            "object" when stored.SpecialType == SpecialType.System_Object || stored.TypeKind == TypeKind.Dynamic => Object(
                stored,
                isVariable
            ),
            "tuple" => Tuple(stored, isVariable),
            "handle" when GeneratorSymbols.IsOrDerives(stored, context.Compilation.GetTypeByMetadataName("Acta.JobHandle")) => Handle(
                stored,
                isVariable
            ),
            { } problem => Explain(isVariable ? "variable" : "step's result", stored, problem),
            _ => null,
        };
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

    private static string? Problem(ITypeSymbol type, Compilation compilation)
    {
        if (type.IsTupleType)
        {
            return "tuple";
        }
        if (type.SpecialType == SpecialType.System_Object || type.TypeKind == TypeKind.Dynamic)
        {
            return "object";
        }
        if (type is IArrayTypeSymbol array)
        {
            return Problem(array.ElementType, compilation);
        }
        if (type is INamedTypeSymbol named)
        {
            if (GeneratorSymbols.IsOrDerives(type, compilation.GetTypeByMetadataName("Acta.JobHandle")))
            {
                return "handle";
            }
            if (SymbolEqualityComparer.Default.Equals(type, compilation.GetTypeByMetadataName("Acta.EntityFrameworkCore.StagedJob")))
            {
                return "StagedJob";
            }
            foreach (var argument in named.TypeArguments)
            {
                if (Problem(argument, compilation) is { } problem)
                {
                    return problem;
                }
            }
        }
        return null;
    }

    private static string Explain(string what, ITypeSymbol stored, string problem) =>
        $"This {what} is declared as {stored}. "
        + (
            problem switch
            {
                "object" => "An object reads back as a JsonElement by default. Declare its type or use JsonElement.",
                "StagedJob" => "A StagedJob cannot be read back. Store its JobRef, once the save has run.",
                _ => "A job handle cannot be read back. Store its JobRef.",
            }
        );

    internal static string? JobProblem(ITypeSymbol stored, bool isInput, Compilation compilation)
    {
        var what = isInput ? "job's input" : "job's result";
        return Problem(stored, compilation) switch
        {
            "tuple" => $"This {what} is declared as {stored}. A tuple's items are fields, which by default are "
                + $"not stored, so {(isInput ? "the handler receives" : "every reader of the result gets")} their default values. "
                + "Declare a record, whose properties are stored.",
            { } problem => Explain(what, stored, problem),
            _ => null,
        };
    }

    private static string Tuple(ITypeSymbol stored, bool isVariable) =>
        (
            isVariable
                ? $"This variable is declared as {stored}. A tuple's items are fields, which by default are not stored, so they "
                    + "are always read back as their default values. "
                : $"This step's result is declared as {stored}. A tuple's items are fields, which by default are not stored: the "
                    + "attempt that runs the body gets what the body made, and after a retry or a wait the same call returns "
                    + "default values in the items' place. "
        ) + "Declare a record, whose properties are stored.";

    private static string Handle(ITypeSymbol stored, bool isVariable) =>
        isVariable
            ? $"This variable is declared as {stored}. A handle is stored and cannot be read back, so this call throws on every "
                + "execution. Store the handle's JobRef."
            : $"This step's result is declared as {stored}, as a body that is a lone enqueue makes it. A handle is stored and cannot "
                + "be read back, so the job fails at its next entry. Await the call in a body that returns nothing, or return the "
                + "handle's JobRef. To commit the job with the step, use the step's transaction. Enqueue with step.EnqueueAsync.";
}
