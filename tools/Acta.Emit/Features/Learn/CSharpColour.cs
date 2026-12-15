using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Acta.Emit.Features.Learn;

/// <summary>
/// C# as the site colours it: keywords, types, calls, strings, numbers and comments, each in a span of its own class. A
/// string a job is stored under is marked with its kind, for the page to say that it is a contract. A setting of a job
/// or a schedule, and an option of an enqueue, is marked with its name, for the page to say what it means.
/// </summary>
/// <remarks>
/// A listing is an excerpt, so nothing in it can be looked up: a name is a type or a call by where it stands, and one
/// whose place does not say stays plain.
/// </remarks>
internal static partial class CSharpColour
{
    /// <summary>The named arguments of <c>[Job]</c> and <c>[Schedule]</c> that the page explains.</summary>
    internal static readonly HashSet<string> Settings = new(
        (
            "MaxAttempts Backoff ExecutionTimeout Deadline DeadlineBehavior JobRetention EventRecording ScheduledDelivery "
            + "FiringFailurePolicy AlertProfile AlertChannelName RunbookUrl ConcurrencyLimit RateLimit RateName Format TimeZoneId "
            + "MisfireStrategy MaxOutstanding FullBehavior Calendar Availability Environments StartAtUtc EndBeforeUtc"
        ).Split(' '),
        StringComparer.Ordinal
    );

    /// <summary>The enqueue options the page explains.</summary>
    internal static readonly HashSet<string> Options = new(
        "IdempotencyKey Lane ConcurrencyKey Priority Delayed NextRunAt Tag TenantName CorrelationKey".Split(' '),
        StringComparer.Ordinal
    );

    /// <summary>
    /// The attributes and calls whose first argument, a string, is a name a job or a part of one is stored under, each
    /// with the kind of name it is.
    /// </summary>
    internal static readonly Dictionary<string, string> ContractCalls = new(StringComparer.Ordinal)
    {
        ["Job"] = "job",
        ["JobNamespace"] = "namespace",
        ["OverrideNamespace"] = "namespace",
        ["RunStepAsync"] = "step",
        ["WaitSignalAsync"] = "signal",
        ["SleepAsync"] = "timer",
        ["SleepUntilAsync"] = "timer",
        ["SetVariableAsync"] = "variable",
        ["GetOrSetVariableAsync"] = "variable",
        ["GetVariableAsync"] = "variable",
        ["GetVariableOrDefaultAsync"] = "variable",
        ["DeleteVariableAsync"] = "variable",
        ["ExistsVariableAsync"] = "variable",
        ["EnqueueChildAsync"] = "child",
        ["CallChildAsync"] = "child",
        ["MapAsync"] = "child",
    };

    // A script takes what an excerpt holds: statements and members side by side, with no class around them.
    private static readonly CSharpParseOptions Excerpt = new(LanguageVersion.Preview, kind: SourceCodeKind.Script);

    public static string Colour(string src)
    {
        var root = CSharpSyntaxTree.ParseText(src, Excerpt).GetRoot();
        var tokens = root.DescendantTokens(descendIntoTrivia: true)
            .Select(token => (token.Span, Class: ClassOf(token)))
            .Where(token => token.Class is not null)
            .Select(token => new Mark(token.Span.Start, token.Span.End, token.Class!));
        var comments = root.DescendantTrivia(descendIntoTrivia: true)
            .Where(trivia => trivia.Kind() is SyntaxKind.SingleLineCommentTrivia or SyntaxKind.MultiLineCommentTrivia)
            .Select(trivia => new Mark(trivia.Span.Start, trivia.Span.End, "c"));
        var hints = Contracts(root)
            .Concat(AttributeSettings(root))
            .Concat(EnqueueOptions(root))
            .Where(hint => src.IndexOf('\n', hint.Start, hint.End - hint.Start) < 0);
        return ListingColour.Paint(src, hints.Concat(tokens).Concat(comments));
    }

    private static string? ClassOf(SyntaxToken token) =>
        token.Kind() switch
        {
            SyntaxKind.NumericLiteralToken => "n",
            SyntaxKind.StringLiteralToken
            or SyntaxKind.Utf8StringLiteralToken
            or SyntaxKind.CharacterLiteralToken
            or SyntaxKind.SingleLineRawStringLiteralToken
            or SyntaxKind.MultiLineRawStringLiteralToken
            or SyntaxKind.InterpolatedStringStartToken
            or SyntaxKind.InterpolatedVerbatimStringStartToken
            or SyntaxKind.InterpolatedSingleLineRawStringStartToken
            or SyntaxKind.InterpolatedMultiLineRawStringStartToken
            or SyntaxKind.InterpolatedStringTextToken
            or SyntaxKind.InterpolatedStringEndToken
            or SyntaxKind.InterpolatedRawStringEndToken => "s",
            SyntaxKind.IdentifierToken => ClassOfName(token),
            var kind => SyntaxFacts.IsKeywordKind(kind) ? "k" : null,
        };

    private static string? ClassOfName(SyntaxToken token) =>
        token.Parent switch
        {
            BaseTypeDeclarationSyntax or DelegateDeclarationSyntax or TypeParameterSyntax => "t",
            MethodDeclarationSyntax or LocalFunctionStatementSyntax or ConstructorDeclarationSyntax => "f",
            IdentifierNameSyntax { IsVar: true } => "k",
            SimpleNameSyntax name when name.FirstAncestorOrSelf<UsingDirectiveSyntax>() is not null => null,
            SimpleNameSyntax name when SyntaxFacts.IsAttributeName(name) => "t",
            SimpleNameSyntax name when IsCalled(name) => token.ValueText == "nameof" ? "k" : "f",
            SimpleNameSyntax name when SyntaxFacts.IsInTypeOnlyContext(name) => "t",
            // The front of a dotted name is a type when it has a capital: a variable has none.
            SimpleNameSyntax { Parent: MemberAccessExpressionSyntax access } name
                when access.Expression == name && char.IsAsciiLetterUpper(token.ValueText[0]) => "t",
            _ => null,
        };

    private static bool IsCalled(SimpleNameSyntax name)
    {
        var whole = name.Parent is MemberAccessExpressionSyntax or MemberBindingExpressionSyntax ? (ExpressionSyntax)name.Parent : name;
        return whole.Parent is InvocationExpressionSyntax call && call.Expression == whole && LastName(whole) == name;
    }

    /// <summary>The name a call or an attribute goes by, without what stands in front of its last dot.</summary>
    private static SimpleNameSyntax? LastName(SyntaxNode node) =>
        node switch
        {
            SimpleNameSyntax name => name,
            MemberAccessExpressionSyntax access => access.Name,
            MemberBindingExpressionSyntax binding => binding.Name,
            QualifiedNameSyntax qualified => qualified.Right,
            AliasQualifiedNameSyntax alias => alias.Name,
            _ => null,
        };

    /// <summary>
    /// The strings a job, or a part of one, is stored under: the first argument of an attribute or a call that stores it.
    /// </summary>
    private static IEnumerable<Mark> Contracts(SyntaxNode root)
    {
        foreach (var node in root.DescendantNodes())
        {
            var (name, first) = node switch
            {
                InvocationExpressionSyntax call => (LastName(call.Expression), call.ArgumentList.Arguments.FirstOrDefault()?.Expression),
                AttributeSyntax attribute => (LastName(attribute.Name), attribute.ArgumentList?.Arguments.FirstOrDefault()?.Expression),
                _ => (null, null),
            };
            if (
                name is not null
                && ContractCalls.TryGetValue(name.Identifier.ValueText, out var kind)
                && first
                    is InterpolatedStringExpressionSyntax
                        or LiteralExpressionSyntax { RawKind: (int)SyntaxKind.StringLiteralExpression }
            )
            {
                yield return Hint(first.Span, "ct", kind);
            }
        }
    }

    /// <summary>
    /// The settings among the arguments of a <c>Job</c> or <c>Schedule</c> attribute: a named argument the page explains,
    /// and a schedule's expression. A named argument that runs over several lines is marked on its name.
    /// </summary>
    private static IEnumerable<Mark> AttributeSettings(SyntaxNode root) =>
        from attribute in SettingAttributes(root)
        from argument in attribute.ArgumentList?.Arguments ?? []
        let name = argument.NameEquals?.Name
        let key = name is not null ? (Settings.Contains(name.Identifier.ValueText) ? Kebab(name.Identifier.ValueText) : null)
        : LastName(attribute.Name)!.Identifier.ValueText.StartsWith("Schedule", StringComparison.Ordinal)
        && attribute.ArgumentList!.Arguments.IndexOf(argument) == 1
            ? "expression"
        : null
        where key is not null
        let lines = argument.GetLocation().GetLineSpan()
        select Hint(name is not null && lines.StartLinePosition.Line != lines.EndLinePosition.Line ? name.Span : argument.Span, "st", key);

    /// <summary>The calls on an enqueue's options that the page explains, each from its name through its closing parenthesis.</summary>
    private static IEnumerable<Mark> EnqueueOptions(SyntaxNode root) =>
        from call in root.DescendantNodes().OfType<InvocationExpressionSyntax>()
        where call.Expression is MemberAccessExpressionSyntax or MemberBindingExpressionSyntax
        let name = LastName(call.Expression)!
        where Options.Contains(name.Identifier.ValueText)
        select Hint(TextSpan.FromBounds(name.SpanStart, call.Span.End), "st", Kebab(name.Identifier.ValueText));

    private static Mark Hint(TextSpan span, string cls, string key) =>
        new(span.Start, span.End, cls, $" data-{cls}=\"{key}\" tabindex=\"0\"");

    /// <summary>
    /// The names given to the arguments of every <c>Job</c> and <c>Schedule</c> attribute in <paramref name="src"/>,
    /// whether the page explains them or not.
    /// </summary>
    internal static IEnumerable<string> SettingNames(string src) =>
        SettingAttributes(CSharpSyntaxTree.ParseText(src, Excerpt).GetRoot())
            .SelectMany(attribute => attribute.ArgumentList?.Arguments ?? [])
            .Where(argument => argument.NameEquals is not null)
            .Select(argument => argument.NameEquals!.Name.Identifier.ValueText);

    private static IEnumerable<AttributeSyntax> SettingAttributes(SyntaxNode root) =>
        root.DescendantNodes()
            .OfType<AttributeSyntax>()
            .Where(attribute =>
                LastName(attribute.Name)?.Identifier.ValueText is "Job" or "JobAttribute" or "Schedule" or "ScheduleAttribute"
            );

    /// <summary>A setting's name as the page keys its card: <c>ExecutionTimeout</c> is <c>execution-timeout</c>.</summary>
    internal static string Kebab(string name) => WordStart().Replace(name, "-$0").ToLowerInvariant();

    [GeneratedRegex("(?<!^)[A-Z]")]
    private static partial Regex WordStart();
}
