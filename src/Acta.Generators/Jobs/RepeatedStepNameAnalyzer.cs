using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;
using static Acta.Generators.DurableNameTemplate;

namespace Acta.Generators;

/// <summary>
/// ACTA0158: a <c>RunStepAsync</c> or <c>RunDbStepAsync</c> whose name is the same text on every pass of the loop it
/// sits in, or of the lambda it sits in when that lambda is handed to an iteration (LINQ, <c>Parallel</c>,
/// <c>ForEach</c>). A step name names one step of the job, so only one pass's body takes effect. A name with an
/// interpolation hole, or one built at run time, is left to the run, and so is a step after which its loop never
/// comes round again.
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
        if (invocation.TargetMethod.Name is not ("RunStepAsync" or "RunDbStepAsync") || !Repeats(invocation))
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
                    if (!LeavesLoop(call, parent))
                    {
                        return true;
                    }
                    break;
                case IAnonymousFunctionOperation lambda when HandedToIteration(lambda):
                    return true;
                case ILocalFunctionOperation:
                    return false;
            }
        }

        return false;
    }

    /// <summary>
    /// Whether every path on from <paramref name="call"/>'s statement leaves <paramref name="loop"/> for good, by a
    /// <c>return</c>, a <c>throw</c> or a <c>break</c> out of it, as the step that ends a loop of waits does. A path that
    /// reaches the end of the loop's body, or a <c>continue</c>, starts the pass that meets the step again.
    /// </summary>
    private static bool LeavesLoop(IOperation call, IOperation loop)
    {
        // A step in the loop's own header runs on every pass, and a lambda between the step and the loop returns to its
        // caller, not out of the loop.
        var at = call.Syntax.FirstAncestorOrSelf<StatementSyntax>();
        if (
            call.SemanticModel is not { } model
            || at is null
            || at == loop.Syntax
            || call.Syntax.Ancestors().TakeWhile(node => node != loop.Syntax).Any(node => node is AnonymousFunctionExpressionSyntax)
        )
        {
            return false;
        }

        // The path is followed outward. `from` is the statement it runs next, the step's own to start with and null when
        // none is left beside `at`, the statement the path is in or has just left.
        for (var from = at; ; from = After(at))
        {
            if (from is not null)
            {
                var flow = model.AnalyzeControlFlow(from, Beside(from).Last());
                if (
                    flow is not { Succeeded: true }
                    || flow.ExitPoints.Any(jump => jump is not (BreakStatementSyntax or ReturnStatementSyntax))
                )
                {
                    return false;
                }

                var breaks = flow.ExitPoints.Any(jump => jump is BreakStatementSyntax);
                if (!flow.EndPointIsReachable && !breaks)
                {
                    return true;
                }

                // Some paths break and some run on: two ways, which are not both followed.
                if (flow.EndPointIsReachable && breaks)
                {
                    return false;
                }

                if (breaks)
                {
                    // A break leaves the nearest loop or switch around the statements, and the path goes on after it.
                    at = at.Ancestors().OfType<StatementSyntax>().First(IsLoopOrSwitch);
                    if (at == loop.Syntax)
                    {
                        return true;
                    }

                    continue;
                }
            }

            // The statements end, and the path goes on after the statement that holds them: a block among statements is
            // that statement itself, and a loop's body ends in its next pass.
            var held = at.Parent is BlockSyntax or SwitchSectionSyntax ? at.Parent : at;
            var holder = held is BlockSyntax { Parent: BlockSyntax or SwitchSectionSyntax } nested
                ? nested
                : held.Parent?.FirstAncestorOrSelf<StatementSyntax>();
            if (holder is null || IsLoopOrSwitch(holder))
            {
                return false;
            }

            at = holder;
        }
    }

    /// <summary>The statements <paramref name="statement"/> is one of, or it alone where it is another's whole body.</summary>
    private static SyntaxList<StatementSyntax> Beside(StatementSyntax statement) =>
        statement.Parent switch
        {
            BlockSyntax block => block.Statements,
            SwitchSectionSyntax section => section.Statements,
            _ => SyntaxFactory.SingletonList(statement),
        };

    private static StatementSyntax? After(StatementSyntax statement) =>
        Beside(statement).SkipWhile(beside => beside != statement).Skip(1).FirstOrDefault();

    private static bool IsLoopOrSwitch(StatementSyntax statement) =>
        statement
            is SwitchStatementSyntax
                or WhileStatementSyntax
                or DoStatementSyntax
                or ForStatementSyntax
                or CommonForEachStatementSyntax;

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
