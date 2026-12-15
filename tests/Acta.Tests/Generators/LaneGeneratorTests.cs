using Xunit;

namespace Acta.Tests.Generators;

/// <summary>
/// <c>[Job(Lane = ...)]</c> is checked at compile time under the name rule, flows into the generated
/// descriptor in canonical lowercase, and cannot ride a scheduled definition.
/// </summary>
public sealed class LaneGeneratorTests
{
    public static TheoryData<string> InvalidLanes =>
        [
            "\"\"",
            "\"   \"",
            "\"has space\"",
            "\"caf\\u00e9\"",
            "\"orders:42\"",
            "\"-lead\"",
            "\"_lead\"",
            "\"trail-\"",
            "\"trail_\"",
            "\"sys\"",
            "\"sys.reserved\"",
            $"\"{new string('l', 129)}\"",
        ];

    [Theory]
    [MemberData(nameof(InvalidLanes))]
    public void Invalid_lane_errors_ACTA0105(string literal)
    {
        var result = ManifestGeneratorDiagnosticTests.RunGenerator(
            $$"""
            using Acta;
            namespace GenTests;

            public static class Handler
            {
                [Job("laned", Lane = {{literal}})]
                public static void Run() { }
            }
            """
        );

        Assert.Single(result.Diagnostics, d => d.Id == "ACTA0105");
    }

    [Theory]
    [InlineData(" Orders.EU-42 ", "orders.eu-42")]
    [InlineData("1042", "1042")]
    [InlineData("charge.1042", "charge.1042")]
    [InlineData("Customer_42", "customer_42")]
    public void Valid_lane_is_emitted_in_canonical_form(string declared, string expected)
    {
        var result = ManifestGeneratorDiagnosticTests.RunGenerator(
            $$"""
            using Acta;
            namespace GenTests;

            public static class Handler
            {
                [Job("laned", Lane = "{{declared}}")]
                public static void Run() { }
            }
            """
        );

        Assert.DoesNotContain(result.Diagnostics, d => d.Id == "ACTA0105");
        Assert.Contains($"Lane = \"{expected}\",", Assert.Single(result.GeneratedTrees).ToString());
    }

    [Fact]
    public void Laned_definition_with_a_schedule_errors_ACTA0121()
    {
        var result = ManifestGeneratorDiagnosticTests.RunGenerator(
            """
            using Acta;
            namespace GenTests;

            public static class Handler
            {
                [Job("laned-tick", Lane = "orders")]
                [Schedule("tick", "0 * * * *")]
                public static void Run() { }
            }
            """
        );

        Assert.Single(result.Diagnostics, d => d.Id == "ACTA0121");
    }
}
