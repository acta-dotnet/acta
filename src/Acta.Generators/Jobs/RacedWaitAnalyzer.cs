using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Acta.Generators;

/// <summary>
/// ACTA0162: <c>Task.WhenAny</c> given the task of a durable wait. A wait that is still pending ends the attempt by
/// throwing, so the task the race hands back says nothing about what happened first. A wait is reported where it is
/// written in the argument, alone or in a list, and where the argument is a local declared with one and written nowhere
/// else. No flow is followed: a task that comes through a field, a parameter, a helper or a local written again is left
/// alone.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
internal sealed class RacedWaitAnalyzer : DiagnosticAnalyzer
{
    /// <summary>The <c>JobContext</c> methods that suspend the job until a timer is due or a signal or a child lands.</summary>
    internal static readonly ImmutableHashSet<string> Waits = ImmutableHashSet.Create(
        System.StringComparer.Ordinal,
        "SleepAsync",
        "SleepUntilAsync",
        "WaitSignalAsync",
        "WaitChildAsync",
        "CallChildAsync",
        "WaitChildrenAsync",
        "MapAsync"
    );

    private const string Message =
        "Task.WhenAny is given a durable wait. A wait that is still pending ends the attempt by throwing, so its task "
        + "finishes at once, and the task Task.WhenAny hands back says nothing about what happened first: the job parks on "
        + "that one wait, or fails because the handler went on after it. For a deadline give the wait its timeout, as in "
        + "WaitSignalAsync(name, timeout). For the first of several events wait for one signal whose value says which "
        + "happened.";

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => ImmutableArray.Create(ManifestDiagnostics.RacedWait);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            var jobContext = start.Compilation.GetTypeByMetadataName(ActaManifestGenerator.JobContextMetadataName);
            var task = start.Compilation.GetTypeByMetadataName(ActaManifestGenerator.TaskMetadataName);
            if (jobContext is not null && task is not null)
            {
                start.RegisterOperationAction(op => Analyze(op, jobContext, task), OperationKind.Invocation);
            }
        });
    }

    private static void Analyze(OperationAnalysisContext context, INamedTypeSymbol jobContext, INamedTypeSymbol task)
    {
        var call = (IInvocationOperation)context.Operation;
        if (call.TargetMethod.Name != "WhenAny" || !SymbolEqualityComparer.Default.Equals(call.TargetMethod.ContainingType, task))
        {
            return;
        }

        foreach (var raced in call.Arguments.SelectMany(argument => Listed(argument.Value)))
        {
            if (IsWait(raced, jobContext) || (raced is ILocalReferenceOperation { Local: var local } && HoldsWait(local, call, jobContext)))
            {
                context.ReportDiagnostic(Diagnostic.Create(ManifestDiagnostics.RacedWait, raced.Syntax.GetLocation(), Message));
            }
        }
    }

    /// <summary>What <paramref name="value"/> hands over: itself, or each element of a list written in place.</summary>
    private static IEnumerable<IOperation> Listed(IOperation value) =>
        value switch
        {
            IConversionOperation conversion => Listed(conversion.Operand),
            ISpreadOperation spread => Listed(spread.Operand),
            IArrayCreationOperation { Initializer: { } initializer } => initializer.ElementValues.SelectMany(Listed),
            ICollectionExpressionOperation list => list.Elements.SelectMany(Listed),
            _ => [value],
        };

    private static bool IsWait(IOperation operation, INamedTypeSymbol jobContext) =>
        operation is IInvocationOperation { TargetMethod: var method }
        && Waits.Contains(method.Name)
        && GeneratorSymbols.IsOrDerives(method.ContainingType, jobContext);

    /// <summary>
    /// Whether <paramref name="local"/> is declared with a wait, or with a list that holds one, and written nowhere else
    /// in the member that holds <paramref name="within"/>.
    /// </summary>
    private static bool HoldsWait(ILocalSymbol local, IOperation within, INamedTypeSymbol jobContext)
    {
        if (
            local.DeclaringSyntaxReferences.FirstOrDefault() is not { } declared
            || within.SemanticModel?.GetOperation(declared.GetSyntax()) is not IVariableDeclaratorOperation declarator
            || declarator.GetVariableInitializer() is not { Value: var value }
            || !Listed(value).Any(held => IsWait(held, jobContext))
        )
        {
            return false;
        }

        var member = within;
        while (member.Parent is { } parent)
        {
            member = parent;
        }

        return !member
            .Descendants()
            .OfType<ILocalReferenceOperation>()
            .Any(reference => SymbolEqualityComparer.Default.Equals(reference.Local, local) && IsWritten(reference));
    }

    /// <summary>Whether <paramref name="target"/> is assigned, alone or in a deconstruction, or handed over by ref or out.</summary>
    private static bool IsWritten(IOperation target) =>
        target.Parent switch
        {
            IAssignmentOperation assignment => assignment.Target == target,
            ITupleOperation tuple => IsWritten(tuple),
            IArgumentOperation { Parameter.RefKind: RefKind.Ref or RefKind.Out } => true,
            _ => false,
        };
}
