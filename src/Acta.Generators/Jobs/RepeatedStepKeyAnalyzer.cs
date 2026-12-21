using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Acta.Generators;

/// <summary>
/// ACTA0160: in the handler of a permanent job (<c>ScheduledDelivery</c>) that calls <c>ResetStateAsync</c>, a
/// <c>RunStepAsync</c> or <c>RunDbStepAsync</c> whose name is the same text at every firing and whose body reads the
/// step's idempotency key, plain or with a constant discriminator. The reset makes the step run again at a later firing,
/// and its key is made from the job and the name, so that firing is handed the key of the first. A name with a hole, a
/// discriminator that is no constant, a body or a reset in code the handler calls, and a reset inside a lambda or a
/// local function are left to the run.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
internal sealed class RepeatedStepKeyAnalyzer : DiagnosticAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => ImmutableArray.Create(ManifestDiagnostics.RepeatedStepKey);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            var jobContext = start.Compilation.GetTypeByMetadataName(ActaManifestGenerator.JobContextMetadataName);
            var job = start.Compilation.GetTypeByMetadataName(ActaManifestGenerator.JobAttributeMetadataName);
            if (jobContext is not null && job is not null)
            {
                start.RegisterOperationBlockAction(block => Analyze(block, jobContext, job));
            }
        });
    }

    private static void Analyze(OperationBlockAnalysisContext context, INamedTypeSymbol jobContext, INamedTypeSymbol job)
    {
        if (context.OwningSymbol is not IMethodSymbol handler || !IsPermanentJob(handler, job))
        {
            return;
        }

        var calls = context
            .OperationBlocks.SelectMany(block => block.Descendants())
            .OfType<IInvocationOperation>()
            .Where(call => GeneratorSymbols.IsOrDerives(call.TargetMethod.ContainingType, jobContext))
            .ToArray();
        if (!calls.Any(call => call.TargetMethod.Name == "ResetStateAsync" && !IsDeferred(call)))
        {
            return;
        }

        foreach (var step in calls.Where(call => call.TargetMethod.Name is "RunStepAsync" or "RunDbStepAsync"))
        {
            foreach (var argument in DurableNameCollector.NameArguments(step, jobContext))
            {
                if (DurableNameTemplate.ReadFixed(argument.Value) is { } name && ReadsFixedKey(step))
                {
                    context.ReportDiagnostic(
                        Diagnostic.Create(
                            ManifestDiagnostics.RepeatedStepKey,
                            argument.Value.Syntax.GetLocation(),
                            $"The step name {argument.Value.Syntax} is the same at every firing, and this permanent job "
                                + "resets its state, so each firing that runs the step hands its body the idempotency key "
                                + "of the first: a provider that still holds the key answers with that first result and "
                                + "does nothing new. Put the firing or the period into the name, such as "
                                + $"$\"{name}.f{{ctx.FiringId:N}}\"."
                        )
                    );
                }
            }
        }
    }

    private static bool IsPermanentJob(IMethodSymbol handler, INamedTypeSymbol job) =>
        handler
            .GetAttributes()
            .Any(attribute =>
                SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, job)
                && attribute.NamedArguments.Any(named =>
                    named.Key == "ScheduledDelivery" && GeneratorSymbols.EnumMemberName(named.Value) == "Permanent"
                )
            );

    /// <summary>Whether a lambda or a local function holds <paramref name="call"/>, so the handler's own statements do not show it run.</summary>
    private static bool IsDeferred(IOperation call)
    {
        for (var parent = call.Parent; parent is not null; parent = parent.Parent)
        {
            if (parent is IAnonymousFunctionOperation or ILocalFunctionOperation)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Whether the lambda that is <paramref name="step"/>'s body reads the key of the step it is handed, plain or with a
    /// discriminator that is a compile-time constant, which adds nothing a firing changes.
    /// </summary>
    private static bool ReadsFixedKey(IInvocationOperation step) =>
        step
            .Arguments.Select(argument => Lambda(argument.Value))
            .OfType<IAnonymousFunctionOperation>()
            .Any(body =>
                body.Symbol.Parameters.FirstOrDefault() is { } handed
                && body.Descendants()
                    .Any(operation =>
                        operation switch
                        {
                            IPropertyReferenceOperation { Property.Name: "IdempotencyKey" } key => Is(key.Instance, handed),
                            IInvocationOperation { TargetMethod.Name: "IdempotencyKeyFor", Arguments.Length: 1 } key => Is(
                                key.Instance,
                                handed
                            ) && key.Arguments[0].Value.ConstantValue.HasValue,
                            _ => false,
                        }
                    )
            );

    private static bool Is(IOperation? instance, IParameterSymbol parameter) =>
        instance is IParameterReferenceOperation reference && SymbolEqualityComparer.Default.Equals(reference.Parameter, parameter);

    /// <summary>The lambda an argument holds, under the delegate creation and the cast that may wrap it.</summary>
    private static IOperation Lambda(IOperation value)
    {
        while (true)
        {
            switch (value)
            {
                case IConversionOperation conversion:
                    value = conversion.Operand;
                    break;
                case IDelegateCreationOperation creation:
                    value = creation.Target;
                    break;
                default:
                    return value;
            }
        }
    }
}
