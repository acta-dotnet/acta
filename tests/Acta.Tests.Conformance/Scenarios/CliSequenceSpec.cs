using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acta.Tests.Conformance.Scenarios;

/// <summary>
/// Conformance for the <c>jobs sequence</c> verbs, run through the CLI host on the container an application builds. A
/// sequence is the ledger's, so the list is kept to a stem of the test's own.
/// </summary>
[ConformanceSpec(
    "cli.sequence",
    "The CLI prints and raises the ledger's sequences",
    Area = "Control",
    Contract = "The sequence verbs print where a sequence stands as the API answers it, and ensure stores or raises one and never lowers it."
)]
public sealed class CliSequenceSpec : ActaStorageTestBase<ConformanceFixture>
{
    [Fact(DisplayName = "Sequence ensure, get and list print what the API answers, and a lower floor changes nothing")]
    public async Task The_verbs_print_what_the_api_answers()
    {
        var ct = TestContext.Current.CancellationToken;
        var sequences = Services.GetRequiredService<IJobs>().Sequences;
        var stem = Unique("invoice");
        var (first, second) = ($"{stem}.2026", $"{stem}.2027");

        Assert.Equal([$"sequence: {first}", "current: 104283"], await RunAsync(["ensure", first, "--at-least", "104283"], ct));
        Assert.Equal(104284, await sequences.NextAsync(first, ct));
        Assert.Equal([$"sequence: {first}", "current: 104284"], await RunAsync(["ensure", first, "--at-least", "7"], ct));
        Assert.Equal([$"sequence: {first}", "current: 104284"], await RunAsync(["get", first], ct));
        Assert.Equal(104284, await sequences.GetCurrentAsync(first, ct));

        await sequences.NextAsync(second, ct);
        Assert.Equal([$"{first}  104284", $"{second}  1"], await RunAsync(["list", "--prefix", stem], ct));

        var page = await RunAsync(["list", "--prefix", stem, "--take", "1"], ct);
        Assert.Equal($"{first}  104284", page[0]);
        const string more = "next-cursor: ";
        Assert.StartsWith(more, page[1], StringComparison.Ordinal);
        Assert.Equal([$"{second}  1"], await RunAsync(["list", "--prefix", stem, "--take", "1", "--after", page[1][more.Length..]], ct));
    }

    private async Task<string[]> RunAsync(string[] args, CancellationToken ct)
    {
        var (output, error) = (new StringWriter(), new StringWriter());
        var invocation = new CliInvocation(["sequence", .. args], [TestNamespace]);
        var exit = await new CliCommandHost(invocation, Services).RunAsync(output, error, ct);
        Assert.Equal((0, ""), (exit, error.ToString()));
        return output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
    }
}
