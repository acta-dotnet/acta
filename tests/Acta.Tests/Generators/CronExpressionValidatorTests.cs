using Acta.Generators;
using Cronos;
using Xunit;

namespace Acta.Tests.Generators;

public sealed class CronExpressionValidatorTests
{
    /// <summary>
    /// The build reads a cron by rules of its own, because an analyzer cannot reference Cronos, and the runtime reads it
    /// with Cronos. Every form of a field is tried in every field, so a form one of the two learns is tried on the other.
    /// </summary>
    [Fact]
    public void The_build_refuses_no_cron_the_runtime_takes()
    {
        var taken = Tokens()
            .SelectMany(token =>
                Enumerable.Range(0, 6).Select(field => string.Join(' ', Stars(6).Select((star, i) => i == field ? token : star)))
            )
            .Append(string.Join(' ', Stars(5)).Replace('*', '?'))
            .Where(Taken)
            .ToList();

        Assert.Contains("* * * L-7W * *", taken);
        Assert.Contains("* * * * * Monl", taken);
        Assert.Contains("? ? ? ? ?", taken);
        Assert.DoesNotContain(taken, expression => !CronExpressionValidator.IsValid(expression));
    }

    private static IEnumerable<string> Stars(int fields) => Enumerable.Repeat("*", fields);

    private static IEnumerable<string> Tokens()
    {
        var values = "0 1 7 8 31 32 59 60 jan DEC Mon SAT".Split(' ');
        var alone = "* ? L l W w LW lw H h L- - # 1,5 1, L,1 1,L mon,FRI ?,1 5W,1 1#2,3".Split(' ');
        var valued = values.SelectMany(
            (value, i) =>
                $"@ @W @w @L @l L-@ L-@W l-@w @#1 @#5 @#6 @-{values[(i + 1) % values.Length]}"
                    .Replace("@", value, StringComparison.Ordinal)
                    .Split(' ')
        );
        var stepped = "* ? 5 1-5 L LW L-1 5W 5L 1#2 H".Split(' ').SelectMany(token => (string[])[$"{token}/5", $"{token}/0", $"{token}/"]);
        return [.. alone, .. valued, .. stepped];
    }

    private static bool Taken(string expression)
    {
        try
        {
            NextOccurrenceCalculator.ParseCron(expression);
            return true;
        }
        catch (CronFormatException)
        {
            return false;
        }
    }
}
