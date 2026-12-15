using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Acta.Generators;

/// <summary>
/// ACTA0157: an expression statement that discards a <c>SignalWaitOutcome</c>, <c>JobOutcome</c>,
/// <c>ChildrenWaitOutcome</c>, or <c>MapOutcome</c> (whether awaited or an unawaited task). Those waits return their
/// timeout or child failure instead of throwing, so discarding the outcome skips checking it; inspect the outcome, call
/// a throwing helper, or assign to <c>_</c> to discard it intentionally.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
internal sealed class DiscardedOutcomeAnalyzer : DiagnosticAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        ImmutableArray.Create(ManifestDiagnostics.DiscardedWaitOutcome);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            var compilation = start.Compilation;
            var signalOutcome = compilation.GetTypeByMetadataName("Acta.SignalWaitOutcome");
            var signalOutcomeOfT = compilation.GetTypeByMetadataName("Acta.SignalWaitOutcome`1");
            var jobOutcome = compilation.GetTypeByMetadataName("Acta.JobOutcome");
            var jobOutcomeOfT = compilation.GetTypeByMetadataName("Acta.JobOutcome`1");
            var childrenOutcome = compilation.GetTypeByMetadataName("Acta.ChildrenWaitOutcome");
            var mapOutcome = compilation.GetTypeByMetadataName("Acta.MapOutcome`1");
            var mapOutcomeOfT = compilation.GetTypeByMetadataName("Acta.MapOutcome`2");
            var anchor = signalOutcome ?? jobOutcome ?? childrenOutcome ?? mapOutcome ?? signalOutcomeOfT ?? jobOutcomeOfT ?? mapOutcomeOfT;
            if (anchor is null || SymbolEqualityComparer.Default.Equals(anchor.ContainingAssembly, compilation.Assembly))
            {
                return;
            }

            var rule = new Rule(
                signalOutcome,
                signalOutcomeOfT,
                jobOutcome,
                jobOutcomeOfT,
                childrenOutcome,
                mapOutcome,
                mapOutcomeOfT,
                compilation.GetTypeByMetadataName("System.Threading.Tasks.Task`1"),
                compilation.GetTypeByMetadataName("System.Threading.Tasks.ValueTask`1"),
                compilation.GetTypeByMetadataName("System.Runtime.CompilerServices.ConfiguredTaskAwaitable`1"),
                compilation.GetTypeByMetadataName("System.Runtime.CompilerServices.ConfiguredValueTaskAwaitable`1")
            );
            start.RegisterOperationAction(rule.Analyze, OperationKind.ExpressionStatement);
        });
    }

    private sealed class Rule(
        INamedTypeSymbol? signalOutcome,
        INamedTypeSymbol? signalOutcomeOfT,
        INamedTypeSymbol? jobOutcome,
        INamedTypeSymbol? jobOutcomeOfT,
        INamedTypeSymbol? childrenOutcome,
        INamedTypeSymbol? mapOutcome,
        INamedTypeSymbol? mapOutcomeOfT,
        INamedTypeSymbol? taskOfT,
        INamedTypeSymbol? valueTaskOfT,
        INamedTypeSymbol? configuredTaskAwaitableOfT,
        INamedTypeSymbol? configuredValueTaskAwaitableOfT
    )
    {
        public void Analyze(OperationAnalysisContext context)
        {
            var statement = (IExpressionStatementOperation)context.Operation;
            var discardedType = statement.Operation switch
            {
                IAwaitOperation awaited => awaited.Type,
                IInvocationOperation invocation => UnwrapTaskResult(invocation.Type),
                _ => null,
            };

            if (discardedType is INamedTypeSymbol named && Describe(named.OriginalDefinition) is { } info)
            {
                var message =
                    $"The returned '{info.TypeName}' is discarded; {info.What} does not throw. "
                    + $"{info.Escalation}, {info.Inspection}, or assign '_ = ...' to discard it intentionally.";
                context.ReportDiagnostic(
                    Diagnostic.Create(ManifestDiagnostics.DiscardedWaitOutcome, statement.Operation.Syntax.GetLocation(), message)
                );
            }
        }

        private ITypeSymbol? UnwrapTaskResult(ITypeSymbol? type)
        {
            if (type is INamedTypeSymbol { IsGenericType: true, TypeArguments.Length: 1 } named)
            {
                var def = named.OriginalDefinition;
                if (
                    Matches(def, taskOfT)
                    || Matches(def, valueTaskOfT)
                    || Matches(def, configuredTaskAwaitableOfT)
                    || Matches(def, configuredValueTaskAwaitableOfT)
                )
                {
                    return named.TypeArguments[0];
                }
            }

            return type;
        }

        private (string TypeName, string What, string Escalation, string Inspection)? Describe(INamedTypeSymbol def)
        {
            if (Matches(def, signalOutcome))
            {
                return (
                    "SignalWaitOutcome",
                    "a wait timeout",
                    "Call '.ThrowIfTimedOut()'",
                    "inspect the outcome ('.TimedOut' / '.Received')"
                );
            }

            if (Matches(def, signalOutcomeOfT))
            {
                return ("SignalWaitOutcome<T>", "a wait timeout", "Call '.ValueOrThrow()' or '.ThrowIfTimedOut()'", "inspect the outcome");
            }

            if (Matches(def, jobOutcome))
            {
                return (
                    "JobOutcome",
                    "a failed, cancelled, or timed-out job",
                    "Call '.ThrowIfFailed()'",
                    "inspect the outcome ('.Succeeded' / '.TimedOut')"
                );
            }

            if (Matches(def, jobOutcomeOfT))
            {
                return (
                    "JobOutcome<TResult>",
                    "a failed, cancelled, or timed-out job",
                    "Call '.ValueOrThrow()' or '.ThrowIfFailed()'",
                    "inspect the outcome"
                );
            }

            if (Matches(def, childrenOutcome))
            {
                return (
                    "ChildrenWaitOutcome",
                    "a failed, cancelled, or timed-out child",
                    "Call '.ThrowIfAnyFailed()'",
                    "inspect the outcome ('.Succeeded' / '.Failed')"
                );
            }

            if (Matches(def, mapOutcome))
            {
                return (
                    "MapOutcome<TKey>",
                    "a failed, cancelled, or timed-out child",
                    "Call '.ThrowIfAnyFailed()'",
                    "inspect the outcome ('.Succeeded' / '.Failed')"
                );
            }

            if (Matches(def, mapOutcomeOfT))
            {
                return (
                    "MapOutcome<TKey, TResult>",
                    "a failed, cancelled, or timed-out child",
                    "Call '.ThrowIfAnyFailed()'",
                    "inspect the outcome ('.Succeeded' / '.Failed')"
                );
            }

            return null;
        }

        private static bool Matches(INamedTypeSymbol actual, INamedTypeSymbol? expected) =>
            expected is not null && SymbolEqualityComparer.Default.Equals(actual, expected);
    }
}
