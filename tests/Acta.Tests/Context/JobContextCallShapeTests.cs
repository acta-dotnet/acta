using Microsoft.CodeAnalysis;
using Xunit;

namespace Acta.Tests.Context;

/// <summary>
/// The shapes a call on <c>ctx</c> takes, compiled against Acta: the map form each argument list binds in both families,
/// the one <c>ResolveAlertAsync</c> with and without a reason, and a token handed to a note refused by the compiler.
/// </summary>
public sealed class JobContextCallShapeTests
{
    [Theory]
    [InlineData("i => new Input(i)", "", "inputs(groupName, items, itemKey, child, configure)")]
    [InlineData("i => new Input(i)", ", o => o.CorrelationKey(\"batch\")", "inputs(groupName, items, itemKey, child, configure)")]
    [InlineData("i => new Input(i)", ", TimeSpan.FromMinutes(5)", "inputs(groupName, items, itemKey, child, timeout, configure)")]
    [InlineData(
        "i => new Input(i)",
        ", TimeSpan.FromMinutes(5), o => o.CorrelationKey(\"batch\")",
        "inputs(groupName, items, itemKey, child, timeout, configure)"
    )]
    [InlineData("i => Calls.Probe(i)", "", "calls(groupName, items, itemKey, child, configure)")]
    [InlineData("i => Calls.Probe(i)", ", o => o.CorrelationKey(\"batch\")", "calls(groupName, items, itemKey, child, configure)")]
    [InlineData("i => Calls.Probe(i)", ", TimeSpan.FromMinutes(5)", "calls(groupName, items, itemKey, child, timeout, configure)")]
    [InlineData(
        "i => Calls.Probe(i)",
        ", TimeSpan.FromMinutes(5), o => o.CorrelationKey(\"batch\")",
        "calls(groupName, items, itemKey, child, timeout, configure)"
    )]
    public void A_map_binds_the_form_its_arguments_name(string child, string rest, string form)
    {
        var (bound, diagnostics) = ContextSnippet.Compile(
            $"await ctx.MapAsync(\"resize\", new[] {{ 1, 2 }}, i => i, {child}{rest});",
            "MapAsync",
            MapDeclarations
        );

        Assert.Empty(diagnostics);
        Assert.Equal(form, $"{(bound!.TypeParameters.Length == 4 ? "calls" : "inputs")}({Parameters(bound)})");
    }

    [Theory]
    [InlineData("await ctx.ResolveAlertAsync(\"open-incident\");")]
    [InlineData("await ctx.ResolveAlertAsync(\"open-incident\", \"Refunded by hand.\");")]
    public void ResolveAlertAsync_with_or_without_a_reason_binds_its_one_form(string statement)
    {
        var (bound, diagnostics) = ContextSnippet.Compile(statement, "ResolveAlertAsync");

        Assert.Empty(diagnostics);
        Assert.Equal("deduplicationKey, reasonMessage", Parameters(bound!));
    }

    // Without the refusal the token would bind as the note's detail.
    [Fact]
    public void A_token_handed_to_a_note_does_not_compile()
    {
        Assert.Contains("CS0619", ContextSnippet.Compile("await ctx.NoteAsync(\"reached\", ct);", "NoteAsync").Diagnostics);
        Assert.Empty(ContextSnippet.Compile("await ctx.NoteAsync(\"reached\", new { Step = 1 });", "NoteAsync").Diagnostics);
    }

    private static string Parameters(IMethodSymbol method) => string.Join(", ", method.Parameters.Select(p => p.Name));

    private const string MapDeclarations = """
        public sealed record Input(int Id);

        public static class Calls
        {
            public static JobCall<Input, int> Probe(int id) => new(new JobContract<Input, int>("default", "probe", JobPayloadFormat.Json), new Input(id));
        }
        """;
}
