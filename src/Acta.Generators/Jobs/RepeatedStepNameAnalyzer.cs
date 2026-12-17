using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;
using static Acta.Generators.DurableNameTemplate;

namespace Acta.Generators;

/// <summary>
/// ACTA0158: a <c>RunStepAsync</c> whose name is the same text on every pass of the loop it sits in, or of the lambda
/// it sits in when that lambda is handed to an iteration (LINQ, <c>Parallel</c>, <c>ForEach</c>). A step name names
/// one step of the job, so only one pass's body takes effect. A name with an interpolation hole, or one built at run
/// time, is left to the run.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
internal sealed class RepeatedStepNameAnalyzer : DiagnosticAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        ImmutableArray.Create(ManifestDiagnostics.RepeatedStepName);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            var jobContext = start.Compilation.GetTypeByMetadataName("Acta.JobContext");
            if (jobContext is not null)
            {
                start.RegisterOperationAction(op => Analyze(op, jobContext), OperationKind.Invocation);
            }
        });
    }

    private static void Analyze(OperationAnalysisContext context, INamedTypeSymbol jobContext)
    {
        var invocation = (IInvocationOperation)context.Operation;
        if (invocation.TargetMethod.Name != "RunStepAsync" || !Repeats(invocation))
        {
            return;
        }

        foreach (var argument in DurableNameCollector.NameArguments(invocation, jobContext))
        {
            if (DurableNameTemplate.Read(argument.Value) is { } name && name.IndexOf(Hole) < 0 && name.IndexOf(NumberHole) < 0)
            {
                context.ReportDiagnostic(
                    Diagnostic.Create(
                        ManifestDiagnostics.RepeatedStepName,
                        argument.Value.Syntax.GetLocation(),
                        $"The step name {argument.Value.Syntax} is the same on every pass, and a step name names one step "
                            + "of the job: passes that run in turn replay the first pass's result without running their "
                            + "body, and passes that run together fail the job. Put what tells the passes apart into the "
                            + $"name, such as $\"{name}-{{item.Id}}\"."
                    )
                );
            }
        }
    }

    /// <summary>Whether <paramref name="call"/> runs once per pass of a loop or of an iteration's lambda around it.</summary>
    private static bool Repeats(IOperation call)
    {
        for (IOperation child = call, parent = call.Parent!; parent is not null; child = parent, parent = parent.Parent!)
        {
            switch (parent)
            {
                // A loop's collection and a for's initializer run once.
                case IForEachLoopOperation each when child != each.Collection:
                case IForLoopOperation loop when !loop.Before.Contains(child):
                case IWhileLoopOperation:
                case IAnonymousFunctionOperation lambda when HandedToIteration(lambda):
                    return true;
                case ILocalFunctionOperation:
                    return false;
            }
        }

        return false;
    }

    private static bool HandedToIteration(IAnonymousFunctionOperation lambda)
    {
        var at = lambda.Parent;
        while (at is IDelegateCreationOperation or IConversionOperation or IParenthesizedOperation)
        {
            at = at.Parent;
        }

        return at is IArgumentOperation { Parent: IInvocationOperation { TargetMethod: var method } }
            && method.ContainingType.OriginalDefinition.ToDisplayString() switch
            {
                "System.Linq.Enumerable"
                or "System.Linq.ParallelEnumerable"
                or "System.Linq.AsyncEnumerable"
                or "System.Threading.Tasks.Parallel" => true,
                "System.Collections.Generic.List<T>" or "System.Array" => method.Name == "ForEach",
                _ => false,
            };
    }
}
