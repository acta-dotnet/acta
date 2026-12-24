using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Acta.Generators;

/// <summary>
/// ACTA0162: <c>Task.WhenAny</c> given the task of a durable wait. A wait that is still pending ends the attempt by
/// throwing, so the task the race hands back says nothing about what happened first. A wait is reported where the argument
/// writes it, alone, in a list or in a LINQ projection, and where the argument is, or is reached from, a local task or
/// collection of tasks that the member puts one into, written there or kept in a task local of its own. That is all that
/// is followed: a wait awaited where it is written, and a task that comes through a field, a parameter or a helper, are
/// left alone.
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
            var chain = Chain(raced).ToArray();
            if (
                chain.Any(link => IsWait(link, jobContext) || ProjectsWait(link, jobContext))
                || (
                    chain.Last() is ILocalReferenceOperation { Local: var local }
                    && HoldsTasks(local.Type, task)
                    && ReceivesWait(local, call, jobContext, task)
                )
            )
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

    /// <summary>
    /// <paramref name="value"/> and what it is reached from, one element access or call at a time: <c>waits.ToArray()[0]</c>,
    /// <c>waits.ToArray()</c>, <c>waits</c>.
    /// </summary>
    private static IEnumerable<IOperation> Chain(IOperation? value)
    {
        for (; value is not null; value = From(value))
        {
            yield return value;
        }

        static IOperation? From(IOperation link) =>
            link switch
            {
                IConversionOperation conversion => conversion.Operand,
                IArrayElementReferenceOperation element => element.ArrayReference,
                IPropertyReferenceOperation { Property.IsIndexer: true } element => element.Instance,
                IImplicitIndexerReferenceOperation element => element.Instance,
                IInvocationOperation { TargetMethod.IsExtensionMethod: true } call => call.Arguments.FirstOrDefault(IsReceiver)?.Value,
                IInvocationOperation call => call.Instance,
                _ => null,
            };
    }

    private static bool IsReceiver(IArgumentOperation argument) => argument.Parameter?.Ordinal == 0;

    private static bool IsWait(IOperation operation, INamedTypeSymbol jobContext) =>
        operation is IInvocationOperation { TargetMethod: var method }
        && Waits.Contains(method.Name)
        && GeneratorSymbols.IsOrDerives(method.ContainingType, jobContext);

    /// <summary>Whether <paramref name="link"/> is a LINQ call one of whose arguments holds a wait, as a <c>Select</c> over children does.</summary>
    private static bool ProjectsWait(IOperation link, INamedTypeSymbol jobContext) =>
        link is IInvocationOperation call
        && call.TargetMethod.ContainingType.ToDisplayString() == "System.Linq.Enumerable"
        && call.Arguments.Any(argument => !IsReceiver(argument) && Holds(argument.Value, jobContext));

    /// <summary>
    /// Whether <paramref name="value"/> holds a wait at any depth, a lambda's body included, or one of the locals in
    /// <paramref name="kept"/>. One under an <c>await</c> is that wait's value and no task, except in an async lambda,
    /// whose own task ends as its wait does.
    /// </summary>
    private static bool Holds(IOperation value, INamedTypeSymbol jobContext, HashSet<ILocalSymbol>? kept = null) =>
        value switch
        {
            IAwaitOperation => false,
            IAnonymousFunctionOperation { Symbol.IsAsync: true } lambda => lambda.Descendants().Any(inner => IsWait(inner, jobContext)),
            ILocalReferenceOperation reference => kept?.Contains(reference.Local) == true,
            _ => IsWait(value, jobContext) || value.ChildOperations.Any(child => Holds(child, jobContext, kept)),
        };

    /// <summary>Whether <paramref name="type"/> is a task, or an array or a collection of tasks.</summary>
    private static bool HoldsTasks(ITypeSymbol type, INamedTypeSymbol task) =>
        GeneratorSymbols.IsOrDerives(type, task)
        || type.AllInterfaces.Concat(type is INamedTypeSymbol self ? [self] : [])
            .Any(implemented =>
                implemented.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IEnumerable_T
                && GeneratorSymbols.IsOrDerives(implemented.TypeArguments[0], task)
            );

    /// <summary>
    /// Whether the member that holds <paramref name="race"/> puts a wait into <paramref name="local"/>: by its initializer,
    /// an assignment to it or to an element of it, or an <c>Add</c>, <c>AddRange</c> or <c>Insert</c>. The wait is written
    /// there, or kept in a task local that was declared with it. A local that is given something else between the last of
    /// these and the race is left alone.
    /// </summary>
    private static bool ReceivesWait(ILocalSymbol local, IOperation race, INamedTypeSymbol jobContext, INamedTypeSymbol task)
    {
        var member = race;
        while (member.Parent is { } parent)
        {
            member = parent;
        }

        var kept = new HashSet<ILocalSymbol>(
            member
                .Descendants()
                .OfType<IVariableDeclaratorOperation>()
                .Where(declared =>
                    HoldsTasks(declared.Symbol.Type, task)
                    && declared.GetVariableInitializer() is { } initial
                    && Holds(initial.Value, jobContext)
                )
                .Select(declared => declared.Symbol),
            SymbolEqualityComparer.Default
        );

        var received = -1;
        var replaced = new List<int>();
        foreach (var operation in member.Descendants())
        {
            var at = operation.Syntax.SpanStart;
            var receives = operation switch
            {
                IVariableDeclaratorOperation declared => Is(declared.Symbol)
                    && declared.GetVariableInitializer() is { } initial
                    && Holds(initial.Value, jobContext, kept),
                IAssignmentOperation assignment => IsLocal(Chain(assignment.Target).Last()) && Holds(assignment.Value, jobContext, kept),
                IInvocationOperation { TargetMethod.Name: "Add" or "AddRange" or "Insert", Instance: { } instance } call => IsLocal(
                    instance
                ) && call.Arguments.Any(argument => Holds(argument.Value, jobContext, kept)),
                _ => false,
            };
            if (receives)
            {
                received = System.Math.Max(received, at);
            }
            else if (IsLocal(operation) && IsReplaced(operation))
            {
                replaced.Add(at);
            }
        }

        return received >= 0 && !replaced.Any(at => at > received && at < race.Syntax.SpanStart);

        bool Is(ILocalSymbol symbol) => SymbolEqualityComparer.Default.Equals(symbol, local);

        bool IsLocal(IOperation operation) => operation is ILocalReferenceOperation reference && Is(reference.Local);

        // Handed over by ref or out, or assigned, alone or in a deconstruction, what is not made from the local itself, as
        // `waits = waits.Where(...)` is.
        bool IsReplaced(IOperation target) =>
            target.Parent switch
            {
                IAssignmentOperation assignment => assignment.Target == target && !assignment.Value.DescendantsAndSelf().Any(IsLocal),
                ITupleOperation tuple => IsReplaced(tuple),
                IArgumentOperation { Parameter.RefKind: RefKind.Ref or RefKind.Out } => true,
                _ => false,
            };
    }
}
