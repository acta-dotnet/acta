using System.Globalization;
using Xunit;

namespace Acta.Tests.Abstractions;

/// <summary>
/// Backoff value type: factory invariants, jitter clamping, and the DSL round trip.
/// </summary>
public sealed class BackoffTests
{
    [Fact]
    public void Fixed_uses_a_flat_curve_with_default_ten_percent_jitter()
    {
        var backoff = Backoff.Fixed(TimeSpan.FromSeconds(30));

        Assert.Equal(TimeSpan.FromSeconds(30), backoff.InitialDelay);
        Assert.Equal(TimeSpan.FromSeconds(30), backoff.MaxDelay);
        Assert.Equal(1.0, backoff.Multiplier);
        Assert.Equal(0.1, backoff.Jitter);
        Assert.Equal("30s ~10%", backoff.ToString());
    }

    [Fact]
    public void Exponential_defaults_to_doubling_with_ten_percent_jitter()
    {
        var backoff = Backoff.Exponential(TimeSpan.FromMinutes(1), TimeSpan.FromHours(8));

        Assert.Equal(TimeSpan.FromMinutes(1), backoff.InitialDelay);
        Assert.Equal(TimeSpan.FromHours(8), backoff.MaxDelay);
        Assert.Equal(2.0, backoff.Multiplier);
        Assert.Equal(0.1, backoff.Jitter);
        Assert.Equal("1m..8h x2 ~10%", backoff.ToString());
    }

    [Fact]
    public void Default_is_one_minute_to_one_day_doubling_with_jitter()
    {
        var backoff = Backoff.Default;

        Assert.Equal(TimeSpan.FromMinutes(1), backoff.InitialDelay);
        Assert.Equal(TimeSpan.FromDays(1), backoff.MaxDelay);
        Assert.Equal(2.0, backoff.Multiplier);
        Assert.Equal(0.1, backoff.Jitter);
    }

    [Fact]
    public void DefaultExpression_parses_to_the_same_default_backoff()
    {
        // The registration/entity canonical default string must parse to exactly Backoff.Default, in both
        // the bare ranged form and the spelled-out form the framework now registers:
        // ranged expressions default multiplier 2.0 / jitter 0.1, matching Default's own construction.
        Assert.Equal(Backoff.Default, Backoff.Parse("1m..1d"));
        Assert.Equal(Backoff.Default, Backoff.Parse("1m..1d x2 ~10%"));
    }

    [Theory(DisplayName = "A jitter is spelled with a tilde, exact is removed, and duplicate clauses are rejected")]
    [InlineData("1m..8h x2 ±10%")]
    [InlineData("1m..8h x2 +-10%")]
    [InlineData("1m..8h x2 10%")]
    [InlineData("1m..8h exact")]
    [InlineData("30s exact")]
    [InlineData("1m..8h x2 x3")]
    [InlineData("1m..8h ~10% ~20%")]
    [InlineData("30s ~0% ~10%")]
    [InlineData("1m..1h xNaN")]
    [InlineData("1m..1h ~NaN%")]
    public void Only_a_single_valid_clause_per_kind_is_accepted(string expression)
    {
        Assert.Throws<FormatException>(() => Backoff.Parse(expression));
        Assert.False(Backoff.TryParse(expression, out _));
        Assert.False(Acta.Generators.BackoffExpressionValidator.TryParseBackoff(expression, out _));
    }

    [Theory]
    [InlineData("30s", 30, 30, 1.0, 0.1, "30s ~10%")]
    [InlineData("30s ~0%", 30, 30, 1.0, 0.0, "30s ~0%")]
    [InlineData("1m..8h", 60, 28800, 2.0, 0.1, "1m..8h x2 ~10%")]
    [InlineData("1m..8h x3", 60, 28800, 3.0, 0.1, "1m..8h x3 ~10%")]
    [InlineData("1m..8h x2 ~20%", 60, 28800, 2.0, 0.2, "1m..8h x2 ~20%")]
    [InlineData("1m..8h ~0%", 60, 28800, 2.0, 0.0, "1m..8h x2 ~0%")]
    [InlineData("PT1M..PT8H x2 ~10%", 60, 28800, 2.0, 0.1, "1m..8h x2 ~10%")]
    [InlineData("30d..90d", 2592000, 7776000, 2.0, 0.1, "30d..90d x2 ~10%")]
    // 0.07 times 100 is a hair over 7 in a double: the text is rounded, or it would not read back.
    [InlineData("30s ~7%", 30, 30, 1.0, 0.07, "30s ~7%")]
    public void Parse_reads_the_backoff_dsl(
        string expression,
        int initialSeconds,
        int maxSeconds,
        double multiplier,
        double jitter,
        string canonical
    )
    {
        var backoff = Backoff.Parse(expression);

        Assert.Equal(TimeSpan.FromSeconds(initialSeconds), backoff.InitialDelay);
        Assert.Equal(TimeSpan.FromSeconds(maxSeconds), backoff.MaxDelay);
        Assert.Equal(multiplier, backoff.Multiplier);
        Assert.Equal(jitter, backoff.Jitter);
        Assert.Equal(canonical, backoff.ToString());
    }

    [Fact]
    public void Duration_parser_accepts_time_only_iso_fallback()
    {
        Assert.Equal(DurationSyntax.ParseDuration("1m"), DurationSyntax.ParseDuration("PT1M"));
    }

    [Theory]
    [InlineData("P1M")]
    [InlineData("1M")]
    [InlineData("P1D")]
    [InlineData("P1DT1H")]
    public void Duration_parser_rejects_calendar_units(string expression)
    {
        Assert.Throws<FormatException>(() => DurationSyntax.ParseDuration(expression));
    }

    [Fact]
    public void ParseHuman_Supports_Days()
    {
        Assert.Equal(TimeSpan.FromDays(90), DurationSyntax.ParseHuman("90d"));
        Assert.Equal(TimeSpan.Zero, DurationSyntax.ParseHuman("0d"));
    }

    [Fact]
    public void A_decimal_duration_is_the_exact_number_of_its_unit()
    {
        // Every whole millisecond up to ten seconds, written in seconds: a double's product falls a tick short of some.
        for (var ms = 0; ms <= 10_000; ms++)
        {
            var written = (ms / 1000m).ToString(CultureInfo.InvariantCulture) + "s";
            Assert.Equal(TimeSpan.FromMilliseconds(ms), DurationSyntax.ParseHuman(written));
        }

        Assert.Equal(TimeSpan.FromMilliseconds(1130), NextOccurrenceCalculator.ParseInterval("1.13s"));
        Assert.Equal(TimeSpan.FromSeconds(66), DurationSyntax.ParseHuman("1.1m"));
        Assert.Equal(TimeSpan.FromMinutes(90), DurationSyntax.ParseHuman("1.5h"));
        Assert.Equal(new TimeSpan(5_000), DurationSyntax.ParseHuman("0.5ms"));
    }

    [Fact]
    public void ParseHuman_Rejects_Unknown_Units_Still()
    {
        Assert.Throws<FormatException>(() => DurationSyntax.ParseHuman("2w"));
    }

    [Fact]
    public void ParseHuman_Rejects_A_Huge_Numeral_As_A_FormatException()
    {
        Assert.Throws<FormatException>(() => DurationSyntax.ParseHuman("99999999999999999999d"));
    }

    [Fact]
    public void TryParse_Rejects_A_Huge_Numeral()
    {
        Assert.False(Backoff.TryParse("99999999999999999999d", out _));
    }

    // One bound in three places: text the factory writes is text the DSL reads, and an expression accepted at
    // runtime (e.g. a definition override) is never rejected in a [Job] attribute.
    [Theory]
    [InlineData(1000, true)]
    [InlineData(1000.0001, false)]
    public void The_factory_the_DSL_and_the_generator_hold_one_multiplier_bound(double multiplier, bool accepted)
    {
        var expression = FormattableString.Invariant($"1s..2s x{multiplier}");
        Backoff Build() => Backoff.Exponential(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), multiplier);

        Assert.Equal(accepted, Backoff.TryParse(expression, out _));
        Assert.Equal(accepted, Acta.Generators.BackoffExpressionValidator.TryParseBackoff(expression, out _));
        if (accepted)
        {
            Assert.Equal(Build(), Backoff.Parse(Build().ToString()));
        }
        else
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => Build());
        }
    }

    // The same parity at the seconds ceiling: what a retry would refuse when it computes the delay is a build error.
    [Fact]
    public void The_seconds_ceiling_matches_the_generator_to_the_tick()
    {
        const string expression = "PT2147483647.0000001S";

        Assert.False(Acta.Generators.BackoffExpressionValidator.TryParseBackoff(expression, out _));
        Assert.Throws<ArgumentOutOfRangeException>(() => BackoffSchedule.ComputeDelaySeconds(1, Backoff.Parse(expression)));
    }

    // An override and a hand-authored descriptor pass this gate instead of the build, so it holds the same ceiling.
    [Theory]
    [InlineData("PT2147483647S", true)]
    [InlineData("PT2147483647.0000001S", false)]
    [InlineData("1m..24856d x2 ~10%", false)]
    public void The_definition_backoff_gate_holds_the_generator_seconds_ceiling(string expression, bool accepted)
    {
        Assert.Equal(accepted, Acta.Generators.BackoffExpressionValidator.TryParseBackoff(expression, out _));
        Assert.Equal(accepted, JobDefinitionRegistration.IsBackoff(expression));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("8h..1m")]
    [InlineData("1m x0.5")]
    public void TryParse_answers_false_for_no_text_and_for_an_expression_out_of_range(string? expression)
    {
        Assert.False(Backoff.TryParse(expression, out var backoff));
        Assert.Equal(default, backoff);
    }

    [Fact]
    public void WithJitter_sets_the_fraction()
    {
        var backoff = Backoff.Exponential(TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(10)).WithJitter(0.3);

        Assert.Equal(0.3, backoff.Jitter);
    }

    [Fact]
    public void ComputeDelaySeconds_rounds_a_sub_second_delay_up_instead_of_collapsing_to_immediate_retry()
    {
        var backoff = Backoff.Fixed(TimeSpan.FromMilliseconds(500));

        Assert.Equal(1, BackoffSchedule.ComputeDelaySeconds(1, backoff));
    }

    [Theory(DisplayName = "A zero first delay stays zero at an attempt whose growth is past what a double holds")]
    [InlineData("0s..1m x1000", 104)]
    [InlineData("0s..1m x2", 1025)]
    public void A_zero_first_delay_retries_at_once_at_any_attempt(string expression, int attempt) =>
        Assert.Equal(0, BackoffSchedule.ComputeDelaySeconds(attempt, Backoff.Parse(expression)));

    [Theory(DisplayName = "DelayFor grows from the first attempt, takes one below it as the first, and stops at the cap")]
    [InlineData(long.MinValue, 5)]
    [InlineData(0, 5)]
    [InlineData(1, 5)]
    [InlineData(2, 10)]
    [InlineData(6, 160)]
    [InlineData(7, 300)]
    [InlineData(int.MaxValue + 1L, 300)]
    [InlineData(long.MaxValue, 300)]
    public void DelayFor_grows_from_the_first_attempt_and_stops_at_the_cap(long attempt, int seconds) =>
        Assert.Equal(TimeSpan.FromSeconds(seconds), Backoff.Parse("5s..5m x2").WithJitter(0).DelayFor(attempt));

    [Theory]
    [InlineData(1)]
    [InlineData(long.MaxValue)]
    public void DelayFor_keeps_a_zero_first_delay_at_zero(long attempt) =>
        Assert.Equal(TimeSpan.Zero, Backoff.Parse("0s..5m x2").DelayFor(attempt));

    [Fact]
    public void DelayFor_answers_the_whole_seconds_a_retry_waits()
    {
        var curve = Backoff.Parse("500ms..1m x1.5 ~0%");

        Assert.Equal([1, 2, 2, 3, 5], Enumerable.Range(1, 5).Select(attempt => curve.DelayFor(attempt).TotalSeconds));
        Assert.All(Enumerable.Range(1, 15), attempt =>
            Assert.Equal(BackoffSchedule.ComputeDelaySeconds(attempt, curve), curve.DelayFor(attempt).TotalSeconds)
        );
    }

    [Fact]
    public void DelayFor_draws_its_jitter_at_each_call_and_never_passes_the_cap()
    {
        var curve = Backoff.Parse("1h..1d x2 ~50%");
        List<TimeSpan> Draw(long attempt) => [.. Enumerable.Range(1, 32).Select(_ => curve.DelayFor(attempt))];

        Assert.True(Draw(1).Distinct().Count() > 1);
        Assert.All(Draw(1), delay => Assert.InRange(delay, TimeSpan.FromMinutes(30), TimeSpan.FromMinutes(90)));
        Assert.All(Draw(long.MaxValue), delay => Assert.InRange(delay, TimeSpan.FromHours(12), TimeSpan.FromDays(1)));
        Assert.Contains(Draw(long.MaxValue), delay => delay < TimeSpan.FromDays(1));
    }

    [Theory]
    [InlineData(1, "1ms ~10%")]
    [InlineData(10_000_400, "1001ms ~10%")]
    public void A_delay_finer_than_a_millisecond_is_written_rounded_up_and_retries_after_the_same_seconds(long ticks, string written)
    {
        var backoff = Backoff.Fixed(TimeSpan.FromTicks(ticks));

        Assert.Equal(written, backoff.ToString());
        Assert.Equal(
            BackoffSchedule.ComputeDelaySeconds(1, backoff.WithJitter(0)),
            BackoffSchedule.ComputeDelaySeconds(1, Backoff.Parse(written).WithJitter(0))
        );
    }

    [Theory]
    [InlineData(2_500_000, "250ms ~10%")]
    [InlineData(0, "0s ~10%")]
    public void A_delay_of_whole_milliseconds_or_none_is_written_as_it_is(long ticks, string written) =>
        Assert.Equal(written, Backoff.Fixed(TimeSpan.FromTicks(ticks)).ToString());

    [Fact]
    public void A_fraction_of_a_second_rounds_up_on_a_delay_too_long_for_a_double_to_hold_it()
    {
        var delay = TimeSpan.FromTicks(912_979_033 * TimeSpan.TicksPerSecond + 1);

        Assert.Equal(912_979_034, DurationSyntax.ToWholeSeconds(delay, nameof(delay)));
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void Exponential_rejects_a_non_finite_multiplier(double multiplier)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            Backoff.Exponential(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(10), multiplier)
        );
    }

    [Fact]
    public void WithJitter_rejects_a_non_finite_fraction()
    {
        var backoff = Backoff.Default;
        Assert.Throws<ArgumentOutOfRangeException>(() => backoff.WithJitter(double.NaN));
    }

    [Fact]
    public void Fixed_rejects_a_negative_delay()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Backoff.Fixed(TimeSpan.FromSeconds(-1)));
    }

    [Fact]
    public void Exponential_rejects_max_below_initial()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Backoff.Exponential(TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(1)));
    }

    [Fact]
    public void Exponential_rejects_a_multiplier_below_one()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            Backoff.Exponential(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(10), multiplier: 0.5)
        );
    }

    [Theory]
    [InlineData(-0.1)]
    [InlineData(1.1)]
    public void WithJitter_rejects_an_out_of_range_fraction(double fraction)
    {
        var backoff = Backoff.Default;
        Assert.Throws<ArgumentOutOfRangeException>(() => backoff.WithJitter(fraction));
    }
}
