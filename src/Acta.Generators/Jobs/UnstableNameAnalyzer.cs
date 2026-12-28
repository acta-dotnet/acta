using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Acta.Generators;

/// <summary>
/// ACTA0161: a name a handler records (a <c>JobContext</c> method's <c>name</c> or <c>groupName</c>), or the
/// discriminator of a step's idempotency key, written with a value that can change from one execution of the job to
/// the next: a new GUID, the clock, a random number, the execution's number or the worker's id. A later execution then
/// looks under another name, or sends another key. Only a read written into the argument itself is reported: a local
/// that holds such a value is left to the run.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
internal sealed class UnstableNameAnalyzer : DiagnosticAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        ImmutableArray.Create(ManifestDiagnostics.UnstableDurableName);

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
        var isKey =
            call.TargetMethod.Name == "IdempotencyKeyFor"
            && call.TargetMethod.ContainingType.ToDisplayString() is "Acta.StepContext" or "Acta.DbStepContext";
        var rest = isKey
            ? "this idempotency key with it: a body that runs again then sends the provider a key it has not seen, and "
                + "the provider acts a second time. Use what stays the same: a fixed label for each effect of the body, or "
                + "a value from the job's input."
            : "this name with it: an execution that follows a retry, a wait or a crash then finds nothing of what an "
                + "earlier one recorded under the name. Use what stays the same: the job's input, ctx.FiringId in a "
                + "scheduled job, or a value that a step or GetOrSetVariableAsync recorded.";
        foreach (var argument in isKey ? call.Arguments : DurableNameCollector.NameArguments(call, jobContext))
        {
            foreach (var read in Changing(argument.Value, jobContext))
            {
                context.ReportDiagnostic(
                    Diagnostic.Create(
                        ManifestDiagnostics.UnstableDurableName,
                        read.Syntax.GetLocation(),
                        $"{read.Syntax} can change from one execution of the job to the next, and {rest}"
                    )
                );
            }
        }
    }

    /// <summary>
    /// The reads in <paramref name="operation"/> that can change between executions. A lambda runs when its caller
    /// chooses, a constant (a <c>nameof</c> among them) reads nothing, and a throw gives the name no text, so none of
    /// the three is entered.
    /// </summary>
    private static IEnumerable<IOperation> Changing(IOperation operation, INamedTypeSymbol jobContext)
    {
        if (operation is IAnonymousFunctionOperation or IThrowOperation || operation.ConstantValue.HasValue)
        {
            return [];
        }

        var within = operation.ChildOperations.SelectMany(child => Changing(child, jobContext));
        return Changes(operation, jobContext) ? within.Prepend(operation) : within;
    }

    private static bool Changes(IOperation operation, INamedTypeSymbol jobContext) =>
        operation switch
        {
            IInvocationOperation { TargetMethod: var method } call => (method.ContainingType.ToDisplayString(), method.Name) switch
            {
                ("System.Guid", "NewGuid" or "CreateVersion7") => true,
                // A generator made here with a seed draws the same numbers on every execution; the seed is read as
                // any other part of the name.
                ("System.Random", _) => call.Instance is not IObjectCreationOperation { Arguments.Length: > 0 },
                ("System.Security.Cryptography.RandomNumberGenerator", _) => true,
                ("System.TimeProvider", "GetUtcNow" or "GetLocalNow" or "GetTimestamp") => true,
                ("System.Diagnostics.Stopwatch", "GetTimestamp") => true,
                _ => false,
            },
            IPropertyReferenceOperation { Property: var property } => (property.ContainingType.ToDisplayString(), property.Name)
                is
                    ("System.DateTime", "Now" or "UtcNow" or "Today")
                    or
                    ("System.DateTimeOffset", "Now" or "UtcNow")
                    or
                    ("System.Environment", "TickCount" or "TickCount64")
                || (
                    property.Name
                        is "ExecutionNumber"
                            or "FailureCount"
                            or "IsLastAttempt"
                            or "WorkerId"
                            or "IsOverdue"
                            or "TimeUntilDeadline"
                    && GeneratorSymbols.IsOrDerives(property.ContainingType, jobContext)
                ),
            _ => false,
        };
}
