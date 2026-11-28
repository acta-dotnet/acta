using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace Acta.Generators;

/// <summary>
/// Finds the durable names a job handler records: the <c>name</c> and <c>groupName</c> arguments of its
/// <c>JobContext</c> calls, in its body and in the methods of this compilation it hands the context to.
/// </summary>
internal static class DurableNameCollector
{
    private const int MaxDepth = 8;

    /// <summary>Every kind, in ordinal order.</summary>
    private static readonly string[] Kinds = ["child", "signal", "step", "timer", "variable"];

    /// <summary>The string <c>name</c> and <c>groupName</c> arguments of a call to a <c>JobContext</c> method.</summary>
    public static IEnumerable<IArgumentOperation> NameArguments(IInvocationOperation invocation, INamedTypeSymbol? jobContext) =>
        IsOrDerives(invocation.TargetMethod.ContainingType, jobContext)
            ? invocation.Arguments.Where(a => a.Parameter is { Name: "name" or "groupName", Type.SpecialType: SpecialType.System_String })
            : [];

    /// <summary>The kind of name a <c>JobContext</c> method records, or null for a method this does not know.</summary>
    public static string? Kind(string method) =>
        method switch
        {
            "RunStepAsync" or "RunStepWithCheckAsync" => "step",
            "WaitSignalAsync" => "signal",
            "SleepAsync" or "SleepUntilAsync" => "timer",
            "SetVariableAsync"
            or "GetVariableAsync"
            or "GetVariableOrDefaultAsync"
            or "GetOrSetVariableAsync"
            or "ExistsVariableAsync"
            or "DeleteVariableAsync" => "variable",
            "EnqueueChildAsync" or "CallChildAsync" or "MapAsync" => "child",
            _ => null,
        };

    /// <summary>
    /// The canonical manifest of the names <paramref name="handler"/> records: ASCII JSON without whitespace, keys and
    /// entries in ordinal order. A kind is unknown when one of its names cannot be read; every kind is when the context
    /// escapes the code this reads, or reaches a call it does not follow: one with no body here, one whose body runtime
    /// dispatch picks, or one more than eight calls deep.
    /// </summary>
    public static string Collect(IMethodSymbol handler, Compilation compilation, CancellationToken ct)
    {
        var jobContext = compilation.GetTypeByMetadataName(ActaManifestGenerator.JobContextMetadataName);
        var names = new HashSet<(string Kind, string Name, string Guard)>();
        var unknown = new HashSet<string>(StringComparer.Ordinal);
        var seen = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default) { handler };
        var queue = new Queue<(IMethodSymbol Method, int Depth)>();
        queue.Enqueue((handler, 0));

        // Breadth first, so each method is read once at its shortest depth, whatever order the calls come in.
        while (queue.Count > 0)
        {
            var (method, depth) = queue.Dequeue();
            if (Body(method, compilation, ct) is not { } body)
            {
                unknown.UnionWith(Kinds);
                continue;
            }

            foreach (var operation in body.Descendants())
            {
                if (IsOrDerives(operation.Type, jobContext) && Escapes(operation, jobContext))
                {
                    unknown.UnionWith(Kinds);
                }

                if (operation is IInvocationOperation call)
                {
                    var configure = call.Arguments.FirstOrDefault(argument => argument.Parameter?.Name == "configure")?.Value;
                    foreach (var argument in NameArguments(call, jobContext))
                    {
                        Record(call.TargetMethod.Name, argument.Parameter!.Name, argument.Value, Guard(call.TargetMethod.Name, configure));
                    }

                    // A local function's body is part of the method that declares it, and is read with it. An extension
                    // block member takes the context as its receiver, which is not one of the call's arguments.
                    var extendsContext =
                        call.TargetMethod.ContainingType is { TypeKind: TypeKind.Extension, ExtensionParameter: { } receiver }
                        && IsOrDerives(receiver.Type, jobContext);
                    if (
                        call.TargetMethod.MethodKind != MethodKind.LocalFunction
                        && (extendsContext || ReceivesContext(call.Arguments, jobContext))
                    )
                    {
                        Follow(call.TargetMethod, depth);
                    }
                }
                else if (operation is IInvalidOperation { Syntax: InvocationExpressionSyntax syntax } unbound)
                {
                    var candidates = unbound.SemanticModel?.GetSymbolInfo(syntax, ct).CandidateSymbols.OfType<IMethodSymbol>().ToArray()
                        ?? [];
                    var contexts = unbound.ChildOperations.Where(child => IsOrDerives(child.Type, jobContext)).ToArray();
                    if (candidates.Length > 0 && candidates.All(candidate => IsOrDerives(candidate.ContainingType, jobContext)))
                    {
                        RecordUnbound(unbound, syntax.ArgumentList.Arguments, candidates);
                    }
                    else if (
                        candidates.Length == 1
                        && (
                            contexts.Length > 0
                                ? contexts.All(context => HandsOver(syntax, context, candidates[0], jobContext))
                                : ReachesContext(candidates[0], jobContext)
                        )
                    )
                    {
                        Follow(candidates[0], depth);
                    }
                    else if (contexts.Length > 0)
                    {
                        unknown.UnionWith(Kinds);
                    }
                }
            }
        }

        return Text(names, unknown);

        void Follow(IMethodSymbol method, int depth)
        {
            var target = method.OriginalDefinition;
            if (depth < MaxDepth && seen.Add(target))
            {
                queue.Enqueue((target, depth + 1));
            }
            else if (!seen.Contains(target))
            {
                unknown.UnionWith(Kinds);
            }
        }

        void Record(string method, string parameter, IOperation value, string guard)
        {
            var kind = Kind(method);
            if (kind is null || Pattern(DurableNameTemplate.Read(value)) is not { } pattern)
            {
                unknown.UnionWith(kind is null ? Kinds : [kind]);
            }
            else if (pattern != "sys" && !pattern.StartsWith("sys.", StringComparison.Ordinal))
            {
                // A map's children are stored as the group name, '/', and a tail derived from the item key.
                names.Add((kind, parameter == "groupName" ? pattern + "/{}" : pattern, kind == "step" ? guard : ""));
            }
        }

        // A call whose argument is another generator's output does not bind, since a generator reads a compilation
        // without it, so its arguments are matched to the parameters of every method it may name.
        void RecordUnbound(IInvalidOperation unbound, SeparatedSyntaxList<ArgumentSyntax> arguments, IMethodSymbol[] candidates)
        {
            var method = candidates[0].Name;
            var fitting = candidates.Where(candidate => arguments.Count <= candidate.Parameters.Length).ToArray();
            if (fitting.Length == 0)
            {
                unknown.UnionWith(Kind(method) is { } kind ? [kind] : Kinds);
                return;
            }

            var parameters = arguments
                .Select((argument, i) => fitting.Select(candidate => Parameter(candidate, argument, i)?.Name).Distinct().ToArray())
                .ToArray();
            var configure = Array.FindIndex(parameters, bound => bound.Contains("configure"));
            var guard =
                configure < 0 ? Guard(method, null)
                : parameters[configure].Length == 1 ? Guard(method, Value(unbound, arguments[configure]))
                : "unknown";
            for (var i = 0; i < arguments.Count; i++)
            {
                if (
                    parameters[i] is { Length: 1 } agreed
                    && agreed[0] is { } parameter and ("name" or "groupName")
                    && Value(unbound, arguments[i]) is { } value
                )
                {
                    Record(method, parameter, value, guard);
                }
                else if (parameters[i].Any(parameter => parameter is "name" or "groupName"))
                {
                    unknown.UnionWith(Kind(method) is { } kind ? [kind] : Kinds);
                }
            }
        }
    }

    private static IParameterSymbol? Parameter(IMethodSymbol method, ArgumentSyntax argument, int position) =>
        argument.NameColon is { } named ? method.Parameters.FirstOrDefault(parameter => parameter.Name == named.Name.Identifier.ValueText)
        : position < method.Parameters.Length ? method.Parameters[position]
        : null;

    private static IOperation? Value(IInvalidOperation unbound, ArgumentSyntax argument) =>
        unbound.ChildOperations.FirstOrDefault(child => child.Syntax == argument.Expression);

    /// <summary>Whether an unbound call passes <paramref name="context"/> by value to a JobContext parameter of <paramref name="method"/>.</summary>
    // A call handed no context records names only through code that reads the context on its own, as a helper with an
    // IJobContextAccessor does: source in this compilation, or an assembly built on Acta. A framework method, such as
    // List.Add taking a generated call, cannot.
    private static bool ReachesContext(IMethodSymbol method, INamedTypeSymbol? jobContext) =>
        !method.DeclaringSyntaxReferences.IsEmpty
        || (
            jobContext is not null
            && method.ContainingAssembly.Modules.Any(module =>
                module.ReferencedAssemblies.Any(reference => reference.Name == jobContext.ContainingAssembly.Name)
            )
        );

    private static bool HandsOver(InvocationExpressionSyntax syntax, IOperation context, IMethodSymbol method, INamedTypeSymbol? jobContext)
    {
        var arguments = syntax.ArgumentList.Arguments;
        var position = arguments.IndexOf(argument => argument.Expression == context.Syntax);
        return position >= 0
            && Parameter(method, arguments[position], position) is { RefKind: RefKind.None } parameter
            && IsOrDerives(parameter.OriginalDefinition.Type, jobContext);
    }

    /// <summary>
    /// Whether a JobContext-typed <paramref name="value"/> can reach code this does not read. It may be a call's or a
    /// property's receiver, a by-value JobContext argument of a call, a local, or part of a JobContext-typed expression,
    /// which is checked in its own turn.
    /// </summary>
    private static bool Escapes(IOperation value, INamedTypeSymbol? jobContext) =>
        // A constant of the context's type can only be null.
        !value.ConstantValue.HasValue
        && !ChecksForNull(value.Parent)
        && value.Parent switch
        {
            IInvocationOperation or IPropertyReferenceOperation or IConditionalAccessOperation => false,
            IVariableInitializerOperation or IExpressionStatementOperation => false,
            ISimpleAssignmentOperation assignment => assignment.Target != value
                && assignment.Target is not (ILocalReferenceOperation or IDiscardOperation),
            // The declared type, since a generic parameter is not a JobContext in the body that takes it.
            IArgumentOperation argument => argument.Parent is not IInvocationOperation
                || argument.Parameter is not { RefKind: RefKind.None } parameter
                || !IsOrDerives(parameter.OriginalDefinition.Type, jobContext),
            IConversionOperation or IConditionalOperation or ICoalesceOperation => !IsOrDerives(value.Parent.Type, jobContext)
                && !ChecksForNull(value.Parent.Parent),
            // Judged with the call, by the methods it may name.
            IInvalidOperation { Syntax: InvocationExpressionSyntax } => false,
            _ => true,
        };

    /// <summary>Whether <paramref name="use"/> only tests a reference for null, which hands it to nothing.</summary>
    private static bool ChecksForNull(IOperation? use) =>
        use
            is IBinaryOperation { OperatorKind: BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals }
                or IIsPatternOperation
                {
                    Pattern: IConstantPatternOperation or INegatedPatternOperation { Pattern: IConstantPatternOperation }
                }
                or IArgumentOperation
                {
                    Parent: IInvocationOperation { TargetMethod: { Name: "ThrowIfNull", ContainingType.Name: "ArgumentNullException" } }
                };

    private static bool IsOrDerives(ITypeSymbol? type, INamedTypeSymbol? jobContext)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(current, jobContext))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ReceivesContext(ImmutableArray<IArgumentOperation> arguments, INamedTypeSymbol? jobContext) =>
        arguments.Any(argument => IsOrDerives(argument.Parameter?.Type, jobContext));

    /// <summary>
    /// The operations of <paramref name="method"/>'s body, or null when this compilation holds none or runtime dispatch
    /// may run another.
    /// </summary>
    private static IOperation? Body(IMethodSymbol method, Compilation compilation, CancellationToken ct)
    {
        method = method.PartialImplementationPart ?? method;
        var dispatched = !method.IsStatic && (method.IsVirtual || method.IsOverride) && !method.IsSealed && !method.ContainingType.IsSealed;
        // A referenced project can arrive as a compilation of its own, whose source is not this compilation's.
        if (
            dispatched
            || method.IsAbstract
            || method.IsExtern
            || method.DeclaringSyntaxReferences.FirstOrDefault() is not { } reference
            || !compilation.ContainsSyntaxTree(reference.SyntaxTree)
        )
        {
            return null;
        }

        var syntax = reference.GetSyntax(ct);
        return compilation.GetSemanticModel(syntax.SyntaxTree).GetOperation(syntax, ct);
    }

    /// <summary>
    /// The template as a run stores it, trimmed and lowercased with each hole as <c>{}</c>, or null when it holds no text
    /// of its own.
    /// </summary>
    private static string? Pattern(string? template)
    {
        var canonical = template?.Trim().ToLowerInvariant();
        return canonical is null || canonical.All(c => c is DurableNameTemplate.Hole or DurableNameTemplate.NumberHole)
            ? null
            : canonical.Replace(DurableNameTemplate.Hole.ToString(), "{}").Replace(DurableNameTemplate.NumberHole.ToString(), "{}");
    }

    /// <summary>The guard of a step <paramref name="method"/> given its <c>configure</c> argument, or empty for an ordinary one.</summary>
    private static string Guard(string method, IOperation? configure)
    {
        if (method == "RunStepWithCheckAsync")
        {
            return "check";
        }

        if (configure is null || configure.ConstantValue is { HasValue: true, Value: null })
        {
            return "";
        }

        if (
            configure is not IDelegateCreationOperation { Target: IAnonymousFunctionOperation options }
            || !options.Body.Descendants().All(IsUnconditional)
        )
        {
            return "unknown";
        }

        return options.Body.Descendants().Any(operation => operation is IInvocationOperation) ? "at-most-once" : "";
    }

    /// <summary>What a <c>configure</c> lambda is made of when it sets the same options on every run.</summary>
    private static bool IsUnconditional(IOperation operation) =>
        operation
            is IExpressionStatementOperation
                or IReturnOperation
                or IParameterReferenceOperation
                or IInvocationOperation { TargetMethod: { Name: "AtMostOnce", ContainingType.Name: "StepOptionsBuilder" } };

    private static string Text(HashSet<(string Kind, string Name, string Guard)> names, HashSet<string> unknown)
    {
        var entries = names
            .OrderBy(entry => entry.Kind, StringComparer.Ordinal)
            .ThenBy(entry => entry.Name, StringComparer.Ordinal)
            .ThenBy(entry => entry.Guard, StringComparer.Ordinal)
            .Select(entry =>
                (entry.Guard.Length == 0 ? "{" : $"{{\"guard\":\"{entry.Guard}\",")
                + $"\"kind\":\"{entry.Kind}\",\"name\":\"{Escape(entry.Name)}\"}}"
            );
        return "{\"manifest\":1,\"names\":["
            + string.Join(",", entries)
            + "],\"unknown\":["
            + string.Join(",", Kinds.Where(unknown.Contains).Select(kind => $"\"{kind}\""))
            + "]}";
    }

    /// <summary>The name as a JSON string's content in ASCII, whatever a suppressed ACTA0152 let through.</summary>
    private static string Escape(string name)
    {
        var text = new StringBuilder(name.Length);
        foreach (var c in name)
        {
            text.Append(c is < ' ' or > '~' or '"' or '\\' ? "\\u" + ((int)c).ToString("x4", CultureInfo.InvariantCulture) : c.ToString());
        }

        return text.ToString();
    }
}
