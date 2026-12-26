using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Acta.Generators;

/// <summary>
/// ACTA0158: a step, a sleep or a signal wait whose name is the same text on every pass of the loop it sits in, or of the
/// lambda it sits in when that lambda is handed to an iteration (LINQ, <c>Parallel</c>, <c>ForEach</c>). A name names one
/// step, timer or signal of the job, so only one pass's body runs, only the first pass sleeps, and every pass gets the
/// first wait's answer. A name with an interpolation hole, or one built at run time, is left to the run, and so is a
/// call after which its loop never comes round again.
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
        var kind = DurableNameCollector.Kind(invocation.TargetMethod.Name);
        if (kind is not ("step" or "timer" or "signal") || !Repeats(invocation))
        {
            return;
        }

        foreach (var argument in DurableNameCollector.NameArguments(invocation, jobContext))
        {
            if (DurableNameTemplate.ReadFixed(argument.Value) is { } name)
            {
                context.ReportDiagnostic(
                    Diagnostic.Create(
                        ManifestDiagnostics.RepeatedStepName,
                        argument.Value.Syntax.GetLocation(),
                        Message(kind, argument.Value.Syntax, name)
                    )
                );
            }
        }
    }

    private static string Message(string kind, SyntaxNode written, string name) =>
        kind switch
        {
            "timer" => $"The sleep name {written} is the same on every pass, and a sleep name names one timer of the job: the "
                + "first pass sleeps and every later pass returns at once. Put what tells the passes apart into the name, "
                + $"such as $\"{name}-{{pass}}\".",
            "signal" => $"The signal name {written} is the same on every pass, and a signal keeps its first value while an "
                + "expired wait stays expired: every pass after the first gets the first pass's answer at once. Put what tells "
                + $"the passes apart into the name, such as $\"{name}-{{pass}}\".",
            _ => $"The step name {written} is the same on every pass, and a step name names one step of the job: passes that run "
                + "in turn replay the first pass's result without running their body, and passes that run together fail the "
                + $"job. Put what tells the passes apart into the name, such as $\"{name}-{{item.Id}}\".",
        };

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
    /// <c>return</c>, a <c>throw</c>, a call that never returns, as <c>ctx.FailAsync</c>, or a <c>break</c> out of it, as
    /// the step that ends a loop of waits does. A path that reaches the end of the loop's body, or a <c>continue</c>,
    /// starts the pass that meets the call again.
    /// </summary>
    private static bool LeavesLoop(IOperation call, IOperation loop)
    {
        // A call in the loop's own header runs on every pass, and a lambda between the call and the loop returns to its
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

        // The path is followed outward. `from` is the statement it runs next, the call's own to start with and null when
        // none is left beside `at`, the statement the path is in or has just left.
        for (var from = at; ; from = After(at))
        {
            if (from is not null)
            {
                // The compiler's flow analysis runs on past a call that never returns, so the path is cut before the first.
                var ahead = Beside(from).SkipWhile(beside => beside != from).ToList();
                var end = ahead.FindIndex(beside => NeverReturns(beside, model));
                if (end == 0)
                {
                    return true;
                }

                var flow = model.AnalyzeControlFlow(from, ahead[end < 0 ? ahead.Count - 1 : end - 1]);
                if (
                    flow is not { Succeeded: true }
                    || flow.ExitPoints.Any(jump => jump is not (BreakStatementSyntax or ReturnStatementSyntax))
                )
                {
                    return false;
                }

                var breaks = flow.ExitPoints.Any(jump => jump is BreakStatementSyntax);
                var runsOn = flow.EndPointIsReachable && end < 0;
                if (!runsOn && !breaks)
                {
                    return true;
                }

                // Some paths break and some run on: two ways, which are not both followed.
                if (runsOn && breaks)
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

    /// <summary>
    /// Whether <paramref name="statement"/> is a call marked as never returning, awaited or not, with a
    /// <c>ConfigureAwait</c> behind it or without: a control call of the context.
    /// </summary>
    private static bool NeverReturns(StatementSyntax statement, SemanticModel model) =>
        statement is ExpressionStatementSyntax { Expression: var expression }
        && (expression is AwaitExpressionSyntax awaited ? awaited.Expression : expression) is InvocationExpressionSyntax call
        && model.GetSymbolInfo(Unconfigured(call)).Symbol is IMethodSymbol method
        && method.GetAttributes().Any(attribute => attribute.AttributeClass?.Name == "DoesNotReturnAttribute");

    /// <summary>The call a <c>ConfigureAwait</c> is written on, or <paramref name="call"/> itself.</summary>
    private static InvocationExpressionSyntax Unconfigured(InvocationExpressionSyntax call) =>
        call.Expression
            is MemberAccessExpressionSyntax
            {
                Name.Identifier.ValueText: "ConfigureAwait",
                Expression: InvocationExpressionSyntax configured
            }
            ? configured
            : call;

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
