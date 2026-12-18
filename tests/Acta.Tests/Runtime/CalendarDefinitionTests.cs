using System.Text.Json;
using Xunit;

namespace Acta.Tests.Runtime;

/// <summary>
/// The catalog's declarative kinds through <see cref="CalendarDefinition.Compile"/>: weekly availability with
/// overnight windows, overrides, and exclusions in a zone across DST; the window algebra; each occurrence kind; the
/// DST gap and fold rules; and the validation that names every problem by its path.
/// </summary>
public sealed class CalendarDefinitionTests
{
    private static readonly TimeZoneInfo Ljubljana = TimeZoneInfo.FindSystemTimeZoneById("Europe/Ljubljana");

    private static DateTime Utc(int month, int day, int hour, int minute = 0, int year = 2027) =>
        new(year, month, day, hour, minute, 0, DateTimeKind.Utc);

    private static IActaAvailabilityCalendar Availability(string json) =>
        CalendarDefinition.Compile(CalendarRole.Availability, json).Availability!;

    private static IActaCalendar Occurrence(string json) => CalendarDefinition.Compile(CalendarRole.Occurrence, json).Calendar!;

    private static CalendarWindow? WindowAt(IActaAvailabilityCalendar c, DateTime at) =>
        c.GetWindowAtOrAfter(new AvailabilityContext(at, Ljubljana));

    private static DateTime? NextAfter(IActaCalendar c, DateTime after) => c.GetNextOccurrence(new CalendarContext(after, Ljubljana));

    private const string OfficeHours = """
        {"kind":"weekly-availability","timeZone":"schedule",
         "weekly":[{"days":["Monday","Tuesday","Wednesday","Thursday","Friday"],"windows":[["09:00","12:00"],["13:00","17:00"]]}],
         "dateOverrides":{"2027-01-08":[["09:00","12:00"]],"2027-01-11":[]},
         "excludedRanges":[{"from":"2027-01-18","to":"2027-01-19"}]}
        """;

    [Fact]
    public void Weekly_windows_resolve_in_the_schedule_zone_with_overrides_and_exclusions()
    {
        // 2027-01-04 is a Monday; Ljubljana is UTC+1 in January.
        var office = Availability(OfficeHours);

        Assert.Equal(new CalendarWindow(Utc(1, 4, 8), Utc(1, 4, 11)), WindowAt(office, Utc(1, 4, 6)));
        Assert.Equal(new CalendarWindow(Utc(1, 4, 8), Utc(1, 4, 11)), WindowAt(office, Utc(1, 4, 10, 30)));
        Assert.Equal(new CalendarWindow(Utc(1, 4, 12), Utc(1, 4, 16)), WindowAt(office, Utc(1, 4, 11)));
        // Friday the 8th is overridden to the morning, Monday the 11th is closed, the 18th and 19th are excluded.
        Assert.Equal(new CalendarWindow(Utc(1, 8, 8), Utc(1, 8, 11)), WindowAt(office, Utc(1, 8, 7)));
        Assert.Equal(new CalendarWindow(Utc(1, 12, 8), Utc(1, 12, 11)), WindowAt(office, Utc(1, 8, 11)));
        Assert.Equal(new CalendarWindow(Utc(1, 20, 8), Utc(1, 20, 11)), WindowAt(office, Utc(1, 15, 16)));
    }

    [Fact]
    public void An_overnight_window_crosses_midnight_and_yields_to_the_next_dates_override()
    {
        var nights = Availability(
            """
            {"kind":"weekly-availability","timeZone":"UTC",
             "weekly":[{"days":["Monday","Tuesday"],"windows":[["22:00","06:00"]]}],
             "dateOverrides":{"2027-01-06":[]}}
            """
        );

        Assert.Equal(new CalendarWindow(Utc(1, 4, 22), Utc(1, 5, 6)), WindowAt(nights, Utc(1, 5, 3)));
        // Tuesday night's window is cut at Wednesday's closed override.
        Assert.Equal(new CalendarWindow(Utc(1, 5, 22), Utc(1, 6, 0)), WindowAt(nights, Utc(1, 5, 7)));
    }

    [Fact]
    public void A_full_day_window_merges_across_dates_and_an_instant_exclusion_splits_it()
    {
        var always = Availability(
            """
            {"kind":"weekly-availability","timeZone":"UTC",
             "weekly":[{"days":["Monday","Tuesday","Wednesday","Thursday","Friday","Saturday","Sunday"],"windows":[["00:00","24:00"]]}],
             "excludedRanges":[{"fromUtc":"2027-01-05T10:00:00Z","toUtc":"2027-01-05T11:00:00Z"}]}
            """
        );

        var window = WindowAt(always, Utc(1, 4, 12));
        Assert.NotNull(window);
        Assert.True(window.Value.StartUtc < Utc(1, 4, 0));
        Assert.Equal(Utc(1, 5, 10), window.Value.EndUtc);
        Assert.Equal(Utc(1, 5, 11), WindowAt(always, Utc(1, 5, 10, 30))!.Value.StartUtc);
    }

    [Fact]
    public void Union_intersection_and_subtraction_compose_windows()
    {
        var mornings = """{"kind":"weekly-availability","timeZone":"UTC","weekly":[{"days":["Monday"],"windows":[["08:00","12:00"]]}]}""";
        var late = """{"kind":"weekly-availability","timeZone":"UTC","weekly":[{"days":["Monday"],"windows":[["11:00","15:00"]]}]}""";
        var lunch = """{"kind":"weekly-availability","timeZone":"UTC","weekly":[{"days":["Monday"],"windows":[["12:00","13:00"]]}]}""";

        var union = Availability($$"""{"kind":"union","of":[{{mornings}},{{late}}]}""");
        var both = Availability($$"""{"kind":"intersection","of":[{{mornings}},{{late}}]}""");
        var minus = Availability($$"""{"kind":"subtraction","from":{{late}},"minus":{{lunch}}}""");

        Assert.Equal(new CalendarWindow(Utc(1, 4, 8), Utc(1, 4, 15)), WindowAt(union, Utc(1, 4, 13)));
        Assert.Equal(new CalendarWindow(Utc(1, 4, 11), Utc(1, 4, 12)), WindowAt(both, Utc(1, 4, 0)));
        Assert.Equal(new CalendarWindow(Utc(1, 11, 11), Utc(1, 11, 12)), WindowAt(both, Utc(1, 4, 12)));
        Assert.Equal(new CalendarWindow(Utc(1, 4, 11), Utc(1, 4, 12)), WindowAt(minus, Utc(1, 4, 0)));
        Assert.Equal(new CalendarWindow(Utc(1, 4, 13), Utc(1, 4, 15)), WindowAt(minus, Utc(1, 4, 12, 30)));
    }

    [Fact]
    public void A_union_with_an_always_open_week_answers_without_following_it_for_ever()
    {
        // The weekly calendar answers an always-open week as one window to the end of its scan, so the union kept
        // asking again past each end, until the date arithmetic overflowed the calendar.
        var always =
            """{"kind":"weekly-availability","timeZone":"UTC","weekly":[{"days":["Monday","Tuesday","Wednesday","Thursday","Friday","Saturday","Sunday"],"windows":[["00:00","24:00"]]}]}""";
        var mornings = """{"kind":"weekly-availability","timeZone":"UTC","weekly":[{"days":["Monday"],"windows":[["08:00","12:00"]]}]}""";
        var union = Availability($$"""{"kind":"union","of":[{{always}},{{mornings}}]}""");
        var at = Utc(1, 4, 13);
        var watch = System.Diagnostics.Stopwatch.StartNew();

        var window = WindowAt(union, at);

        Assert.NotNull(window);
        Assert.True(window.Value.StartUtc <= at);
        Assert.True(window.Value.EndUtc > at.AddDays(365), $"the window ended at {window.Value.EndUtc:O}");
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30), $"the answer took {watch.Elapsed}");
    }

    [Fact]
    public void At_opening_over_a_union_open_for_two_months_opens_once()
    {
        // Two calendars open on alternate days for ten weeks make one open run, which the union answers whole, so its
        // only opening is its start.
        static string Days(int parity) =>
            string.Join(
                ',',
                Enumerable
                    .Range(0, 70)
                    .Where(day => day % 2 == parity)
                    .Select(day => $"\"{new DateOnly(2027, 1, 1).AddDays(day):yyyy-MM-dd}\":[[\"00:00\",\"24:00\"]]")
            );
        static string Operand(int parity) =>
            """{"kind":"weekly-availability","timeZone":"UTC","weekly":[],"dateOverrides":{""" + Days(parity) + "}}";
        var union = """{"kind":"union","of":[""" + Operand(0) + "," + Operand(1) + "]}";
        var openings = Occurrence("""{"kind":"at-opening","availability":""" + union + "}");

        Assert.Equal(Utc(1, 1, 0), NextAfter(openings, Utc(12, 31, 0, year: 2026)));
        Assert.Null(NextAfter(openings, Utc(1, 1, 0)));
    }

    [Fact]
    public void Explicit_instants_resolve_locals_in_the_zone_and_exhaust()
    {
        var fixedDates = Occurrence(
            """{"kind":"explicit-instants","instants":["2027-03-15T16:00","2027-01-15T16:00:00Z","2027-04-15T16:00"]}"""
        );

        Assert.Equal(Utc(1, 15, 16), NextAfter(fixedDates, Utc(1, 1, 0)));
        // March is still UTC+1 on the 15th; April is UTC+2.
        Assert.Equal(Utc(3, 15, 15), NextAfter(fixedDates, Utc(1, 15, 16)));
        Assert.Equal(Utc(4, 15, 14), NextAfter(fixedDates, Utc(3, 15, 15)));
        Assert.Null(NextAfter(fixedDates, Utc(4, 15, 14)));
    }

    [Fact]
    public void Daily_local_times_skip_excluded_dates_and_decide_a_dst_gap_and_fold()
    {
        var daily = Occurrence("""{"kind":"daily-local-time","times":["02:30"],"days":["Sunday"],"excludedDates":["2027-01-10"]}""");

        Assert.Equal(Utc(1, 3, 1, 30), NextAfter(daily, Utc(1, 1, 0)));
        Assert.Equal(Utc(1, 17, 1, 30), NextAfter(daily, Utc(1, 3, 1, 30)));
        // 2027-03-28 springs forward at 02:00 local: 02:30 does not exist and resolves to the instant time resumes, 01:00Z.
        Assert.Equal(Utc(3, 28, 1), NextAfter(daily, Utc(3, 27, 0)));
        // 2027-10-31 falls back at 03:00 local: 02:30 happens twice and resolves to the earlier, 00:30Z.
        Assert.Equal(Utc(10, 31, 0, 30), NextAfter(daily, Utc(10, 30, 0)));
    }

    [Fact]
    public void A_business_day_source_selects_the_nth_eligible_date_of_each_period()
    {
        var lastOfMonth = Occurrence(
            """{"kind":"business-day","timeZone":"UTC","select":"last","period":"month","holidays":["2027-01-29"],"time":"16:00"}"""
        );
        var secondOfWeek = Occurrence(
            """{"kind":"business-day","timeZone":"UTC","select":"first","period":"week","nth":2,"time":"09:00"}"""
        );

        // January 2027 ends on a Sunday; the 29th is a holiday, so the last business day is Thursday the 28th.
        Assert.Equal(Utc(1, 28, 16), NextAfter(lastOfMonth, Utc(1, 1, 0)));
        Assert.Equal(Utc(2, 26, 16), NextAfter(lastOfMonth, Utc(1, 28, 16)));
        Assert.Equal(Utc(1, 5, 9), NextAfter(secondOfWeek, Utc(1, 4, 0)));
        Assert.Equal(Utc(1, 12, 9), NextAfter(secondOfWeek, Utc(1, 5, 9)));
    }

    [Fact]
    public void A_business_day_source_counts_quarters_from_january_april_july_and_october()
    {
        var first = Occurrence("""{"kind":"business-day","timeZone":"UTC","select":"first","period":"quarter","time":"09:00"}""");
        var last = Occurrence("""{"kind":"business-day","timeZone":"UTC","select":"last","period":"quarter","time":"16:00"}""");

        // Asked from inside a quarter, the first business day is the next quarter's and the last is this quarter's own.
        Assert.Equal(Utc(4, 1, 9), NextAfter(first, Utc(2, 10, 0)));
        Assert.Equal(Utc(7, 1, 9), NextAfter(first, Utc(5, 20, 0)));
        Assert.Equal(Utc(10, 1, 9), NextAfter(first, Utc(9, 30, 0)));
        // 2028 opens on a Saturday.
        Assert.Equal(Utc(1, 3, 9, year: 2028), NextAfter(first, Utc(11, 15, 0)));
        Assert.Equal(Utc(3, 31, 16), NextAfter(last, Utc(2, 10, 0)));
        Assert.Equal(Utc(6, 30, 16), NextAfter(last, Utc(5, 20, 0)));
        Assert.Equal(Utc(12, 31, 16), NextAfter(last, Utc(12, 1, 0)));
    }

    [Fact]
    public void At_opening_fires_at_each_window_start_and_a_union_merges_sources()
    {
        var openings = Occurrence($$"""{"kind":"at-opening","availability":{{OfficeHours}}}""");
        var merged = Occurrence(
            """
            {"kind":"union","of":[
              {"kind":"explicit-instants","instants":["2027-01-04T10:00:00Z"]},
              {"kind":"explicit-instants","instants":["2027-01-04T09:00:00Z","2027-01-04T11:00:00Z"]}]}
            """
        );

        Assert.Equal(Utc(1, 4, 8), NextAfter(openings, Utc(1, 2, 0)));
        Assert.Equal(Utc(1, 4, 12), NextAfter(openings, Utc(1, 4, 8)));
        Assert.Equal(Utc(1, 5, 8), NextAfter(openings, Utc(1, 4, 12)));
        Assert.Equal(Utc(1, 4, 9), NextAfter(merged, Utc(1, 4, 0)));
        Assert.Equal(Utc(1, 4, 10), NextAfter(merged, Utc(1, 4, 9)));
    }

    [Fact]
    public void The_canonical_form_and_hash_ignore_whitespace()
    {
        var a = CalendarDefinition.Compile(CalendarRole.Availability, OfficeHours);
        var b = CalendarDefinition.Compile(CalendarRole.Availability, OfficeHours.Replace("\n", "").Replace(" ", ""));

        Assert.Equal(a.ContentHash, b.ContentHash);
        Assert.Equal("weekly-availability", a.Kind);
        Assert.DoesNotContain((byte)'\n', a.CanonicalJson.ToArray());
    }

    // A file may name the schema it is written against, for an editor. It is no part of the definition: the stored form
    // and the hash are those of the same definition without it, so adding it makes no new version.
    [Fact]
    public void A_root_schema_member_is_read_and_left_out_of_the_stored_definition()
    {
        var plain = CalendarDefinition.Compile(CalendarRole.Availability, OfficeHours);
        var bound = CalendarDefinition.Compile(
            CalendarRole.Availability,
            OfficeHours.Insert(OfficeHours.IndexOf('{') + 1, """ "$schema": "https://useacta.net/schemas/calendar-definition-v1.json", """)
        );

        Assert.Equal(plain.ContentHash, bound.ContentHash);
        Assert.Equal(plain.CanonicalJson.ToArray(), bound.CanonicalJson.ToArray());
    }

    [Theory]
    [InlineData("""{"$schema":5,"kind":"daily-local-time","times":["09:00"]}""", "$.$schema: a string")]
    [InlineData(
        """{"kind":"union","of":[{"$schema":"x","kind":"daily-local-time","times":["09:00"]}]}""",
        "$.of[0].$schema: not a property of this kind."
    )]
    public void A_schema_member_is_a_string_and_only_the_root_takes_one(string json, string problem)
    {
        var ex = Assert.Throws<CalendarDefinitionException>(() => CalendarDefinition.Compile(CalendarRole.Occurrence, json));

        Assert.Contains(ex.Problems, p => p.StartsWith(problem, StringComparison.Ordinal));
    }

    // A weekday is one exact English name. An enum parse also took a number, a padded name, a comma-separated list, or
    // another case, and read each as some day or as none.
    [Theory]
    [InlineData("\"1\"")]
    [InlineData("\"Monday,Tuesday\"")]
    [InlineData("\" Monday\"")]
    [InlineData("\"monday\"")]
    [InlineData("\"FRIDAY\"")]
    public void A_weekday_that_is_no_name_is_refused(string day)
    {
        var json = $$"""{"kind":"daily-local-time","times":["09:00"],"days":[{{day}}]}""";

        var ex = Assert.Throws<CalendarDefinitionException>(() => CalendarDefinition.Compile(CalendarRole.Occurrence, json));

        Assert.Contains("$.days[0]: a weekday is Monday to Sunday, spelled exactly so.", ex.Problems);
    }

    // A week that never closes is answered as far as its scan goes, and the next answer starts inside that window: an
    // opening read from it would be an instant nothing opened at, alone or through a union.
    [Theory]
    [InlineData(
        """{"kind":"weekly-availability","timeZone":"UTC","weekly":[{"days":["Monday","Tuesday","Wednesday","Thursday","Friday","Saturday","Sunday"],"windows":[["00:00","24:00"]]}]}"""
    )]
    [InlineData(
        """{"kind":"union","of":[{"kind":"weekly-availability","timeZone":"UTC","weekly":[{"days":["Monday","Tuesday","Wednesday","Thursday","Friday","Saturday","Sunday"],"windows":[["00:00","24:00"]]}]}]}"""
    )]
    public void At_opening_refuses_an_availability_that_stays_open_past_its_scan(string availability)
    {
        var openings = Occurrence("""{"kind":"at-opening","availability":""" + availability + "}");

        var ex = Assert.Throws<InvalidOperationException>(() => NextAfter(openings, Utc(1, 4, 12)));

        Assert.Contains("stays open", ex.Message, StringComparison.Ordinal);
    }

    // A run longer than one answer reaches is followed to its real end: 1,200 open days through a union, a closed day,
    // and the day that opens after it.
    [Fact]
    public void At_opening_follows_a_run_longer_than_one_answer_to_the_opening_after_it()
    {
        static string Days(int parity) =>
            string.Join(
                ',',
                Enumerable
                    .Range(0, 1200)
                    .Where(day => day % 2 == parity)
                    .Append(parity == 0 ? 1201 : -1)
                    .Where(day => day >= 0)
                    .Select(day => $"\"{new DateOnly(2027, 1, 1).AddDays(day):yyyy-MM-dd}\":[[\"00:00\",\"24:00\"]]")
            );
        static string Operand(int parity) =>
            """{"kind":"weekly-availability","timeZone":"UTC","weekly":[],"dateOverrides":{""" + Days(parity) + "}}";
        var union = """{"kind":"union","of":[""" + Operand(0) + "," + Operand(1) + "]}";
        var openings = Occurrence("""{"kind":"at-opening","availability":""" + union + "}");

        Assert.Equal(Utc(1, 1, 0), NextAfter(openings, Utc(12, 31, 0, year: 2026)));
        Assert.Equal(new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddDays(1201), NextAfter(openings, Utc(1, 1, 0)));
    }

    [Theory]
    [InlineData("""{"kind":"explicit-instants","instants":[]}""", "$.kind: 'explicit-instants' is an occurrence source")]
    [InlineData("""{"kind":"weekly-availability"}""", "$: a weekly-availability needs weekly rules or date overrides.")]
    [InlineData(
        """{"kind":"weekly-availability","weekly":[{"days":["Monday"],"windows":[]}]}""",
        "$.weekly[0].windows: list at least one window"
    )]
    [InlineData(
        """{"kind":"weekly-availability","weekly":[{"days":["Funday"],"windows":[["09:00","09:00"]]}]}""",
        "$.weekly[0].days[0]: a weekday"
    )]
    [InlineData(
        """{"kind":"weekly-availability","weekly":[{"days":["Monday"],"windows":[["09:00","09:00"]]}]}""",
        "$.weekly[0].windows[0]: a window ends after it starts"
    )]
    [InlineData(
        """{"kind":"weekly-availability","timeZone":"Mars/Olympus","weekly":[{"days":["Monday"],"windows":[["09:00","10:00"]]}]}""",
        "$.timeZone: 'Mars/Olympus'"
    )]
    [InlineData(
        """{"kind":"weekly-availability","weekly":[{"days":["Monday"],"windows":[["09:00","10:00"]]}],"colour":"blue"}""",
        "$.colour: not a property"
    )]
    [InlineData("""{"kind":"subtraction","from":{"kind":"union","of":[]},"minus":5}""", "$.from.of: list at least one operand.")]
    [InlineData("""[1,2]""", "$: a definition is an object with a kind.")]
    [InlineData("""{"kind":5}""", "$.kind: a definition names its kind.")]
    [InlineData(
        """{"kind":"lunar"}""",
        "$.kind: 'lunar' is not an availability kind; use one of weekly-availability, union, intersection, subtraction"
    )]
    [InlineData("""{"kind":"weekly-availability","weekly":[5]}""", "$.weekly[0]: a weekly rule is an object with days and windows.")]
    [InlineData(
        """{"kind":"weekly-availability","weekly":[{"days":["Monday"],"windows":[["09:00","10:00"]]}],"excludedRanges":[5]}""",
        "$.excludedRanges[0]: an excluded range is {from, to} as dates or {fromUtc, toUtc} as instants."
    )]
    [InlineData(
        """{"kind":"weekly-availability","weekly":[{"days":["Monday"],"windows":[["09:00","10:00"]]}],"excludedRanges":[{"fromUtc":"2027-01-05T10:00:00Z","toUtc":"2027-01-05T10:00:00Z"}]}""",
        "$.excludedRanges[0]: toUtc must be after fromUtc."
    )]
    [InlineData(
        """{"kind":"weekly-availability","weekly":[{"days":["Monday"],"windows":[["09:00","10:00"]]}],"excludedRanges":[{"from":"2027-08-02","to":"2027-08-01"}]}""",
        "$.excludedRanges[0]: to must not be before from."
    )]
    [InlineData(
        """{"kind":"union","of":[{"kind":"weekly-availability","weekly":[{"days":["Monday"],"windows":[["09:00","10:00"]]}]},{"kind":"weekly-availability","weekly":[{"days":["Monday"],"windows":[["09:00","10:00"]]}],"colour":"blue"}]}""",
        "$.of[1].colour: not a property"
    )]
    [InlineData(
        """{"kind":"union","timeZone":"UTC","of":[{"kind":"weekly-availability","weekly":[{"days":["Monday"],"windows":[["09:00","10:00"]]}]}]}""",
        "$.timeZone: not a property of this kind."
    )]
    [InlineData(
        """{"kind":"weekly-availability","weekly":[{"days":["Monday"],"windows":[["09:00","10:00"]]}],"excludedRanges":[{"fromUtc":"2027-01-05T10:00:00","toUtc":"2027-01-05T11:00:00Z"}]}""",
        "$.excludedRanges[0].fromUtc: an instant is UTC with a Z"
    )]
    [InlineData(
        """{"kind":"weekly-availability","weekly":[{"days":["Monday"],"windows":[["09:00","10:00"]]}],"excludedRanges":[{"fromUtc":"2027-01-05T10:00:00Z","toUtc":"2027-01-05T13:00:00+02:00"}]}""",
        "$.excludedRanges[0].toUtc: an instant is UTC with a Z"
    )]
    public void A_bad_availability_definition_names_each_problem_by_its_path(string json, string problem)
    {
        var ex = Assert.Throws<CalendarDefinitionException>(() => CalendarDefinition.Compile(CalendarRole.Availability, json));

        Assert.Contains(ex.Problems, p => p.StartsWith(problem, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("""{"kind":"weekly-availability","weekly":[]}""", "$.kind: 'weekly-availability' is an availability calendar")]
    [InlineData("""{"kind":"explicit-instants","instants":["yesterday"]}""", "$.instants[0]: 'yesterday' is neither")]
    [InlineData("""{"kind":"business-day","select":"middle","period":"month","time":"16:00"}""", "$.select: one of first, last.")]
    [InlineData("""{"kind":"business-day","select":"first","period":"month","nth":0,"time":"16:00"}""", "$.nth: nth is a whole number")]
    [InlineData("""{"kind":"business-day","select":"last","of":"month","time":"16:00"}""", "$.period: required.")]
    [InlineData("""{"kind":"business-day","select":"last","of":"month","time":"16:00"}""", "$.of: ")]
    [InlineData("""{"kind":"daily-local-time","times":["25:00"]}""", "$.times[0]: a time is HH:mm")]
    [InlineData("""{"kind":"daily-local-time"}""", "$.times: required.")]
    [InlineData(
        """{"kind":"daily-local-time","timeZone":" ","times":["09:00"]}""",
        "$.timeZone: ' ' is not a zone id: use \"schedule\", \"UTC\", or an IANA id such as Europe/Ljubljana."
    )]
    [InlineData("""{"kind":"daily-local-time","timeZone":"Mars/Olympus","times":["09:00"]}""", "$.timeZone: 'Mars/Olympus' is not a zone")]
    public void A_bad_occurrence_definition_names_each_problem_by_its_path(string json, string problem)
    {
        var ex = Assert.Throws<CalendarDefinitionException>(() => CalendarDefinition.Compile(CalendarRole.Occurrence, json));

        Assert.Contains(ex.Problems, p => p.StartsWith(problem, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("""{"toUtc":"2027-01-05T11:00:00Z"}""", "$.excludedRanges[0].fromUtc: required.")]
    [InlineData("""{"fromUtc":"2027-01-05T10:00:00Z"}""", "$.excludedRanges[0].toUtc: required.")]
    public void An_excluded_range_of_instants_with_one_end_names_the_other_required(string range, string problem)
    {
        var ex = Assert.Throws<CalendarDefinitionException>(() =>
            Availability(
                $$"""{"kind":"weekly-availability","weekly":[{"days":["Monday"],"windows":[["09:00","10:00"]]}],"excludedRanges":[{{range}}]}"""
            )
        );

        Assert.Equal([problem], ex.Problems);
    }

    // Only an empty list asks for an instant; an item that is no instant, and a value that is no list, have their own problem.
    [Theory]
    [InlineData("""{"kind":"explicit-instants","instants":[]}""", "$.instants: list at least one instant.")]
    [InlineData(
        """{"kind":"explicit-instants","instants":["bad"]}""",
        "$.instants[0]: 'bad' is neither a UTC instant (2027-01-15T16:00:00Z) nor a local date-time (2027-01-15T16:00)."
    )]
    [InlineData("""{"kind":"explicit-instants","instants":[123]}""", "$.instants[0]: an instant is a string.")]
    [InlineData("""{"kind":"explicit-instants"}""", "$.instants: required.")]
    [InlineData("""{"kind":"explicit-instants","instants":"2027-01-15T16:00:00Z"}""", "$.instants: a list.")]
    public void Explicit_instants_with_none_that_reads_name_each_problem_once(string json, string problem)
    {
        var ex = Assert.Throws<CalendarDefinitionException>(() => Occurrence(json));

        Assert.Equal([problem], ex.Problems);
    }

    // The operands, times and weekdays follow the instants' rule: only an empty list asks for an item.
    [Theory]
    [InlineData("""{"kind":"union","of":[]}""", "$.of: list at least one operand.")]
    [InlineData("""{"kind":"union","of":[5]}""", "$.of[0]: a definition is an object with a kind.")]
    [InlineData("""{"kind":"union"}""", "$.of: required.")]
    [InlineData("""{"kind":"union","of":"x"}""", "$.of: a list.")]
    [InlineData("""{"kind":"daily-local-time","times":[]}""", "$.times: list at least one time.")]
    [InlineData("""{"kind":"daily-local-time","times":["9:00"]}""", "$.times[0]: a time is HH:mm or HH:mm:ss.")]
    [InlineData("""{"kind":"daily-local-time"}""", "$.times: required.")]
    [InlineData("""{"kind":"daily-local-time","times":"09:00"}""", "$.times: a list.")]
    [InlineData("""{"kind":"daily-local-time","times":["09:00"],"days":[]}""", "$.days: list at least one weekday.")]
    [InlineData(
        """{"kind":"daily-local-time","times":["09:00"],"days":["Funday"]}""",
        "$.days[0]: a weekday is Monday to Sunday, spelled exactly so."
    )]
    [InlineData("""{"kind":"daily-local-time","times":["09:00"],"days":"Monday"}""", "$.days: a list.")]
    public void Operands_times_and_weekdays_with_none_that_reads_name_each_problem_once(string json, string problem)
    {
        var ex = Assert.Throws<CalendarDefinitionException>(() => Occurrence(json));

        Assert.Equal([problem], ex.Problems);
    }

    // A list read past the definition's item budget is not empty: the budget is its one problem.
    [Fact]
    public void A_list_past_the_item_budget_is_not_asked_for_an_item()
    {
        var times = string.Join(",", Enumerable.Repeat("\"09:00\"", CalendarDefinition.MaxItems));

        var ex = Assert.Throws<CalendarDefinitionException>(() =>
            Occurrence($$"""{"kind":"daily-local-time","times":[{{times}}],"days":["Monday"]}""")
        );

        Assert.Equal([$"$.days: the definition lists more than {CalendarDefinition.MaxItems} items."], ex.Problems);
    }

    // A deploy step prints the message: every problem with its path, one per line, under one line that says what failed.
    [Fact]
    public void A_refused_definition_message_lists_every_problem_on_its_own_line()
    {
        var ex = Assert.Throws<CalendarDefinitionException>(() =>
            Availability(
                """{"kind":"weekly-availability","timeZone":"UTC","weekly":[{"days":["Someday"],"windows":[["09:00","25:00"]]}]}"""
            )
        );

        Assert.True(ex.Problems.Count >= 2, ex.Message);
        Assert.All(ex.Problems, p => Assert.StartsWith("$", p, StringComparison.Ordinal));
        Assert.Contains(ex.Problems, p => p.StartsWith("$.weekly[0].days[0]", StringComparison.Ordinal));
        Assert.Equal(["The calendar definition does not compile:", .. ex.Problems], ex.Message.Split(Environment.NewLine));
    }

    [Theory]
    [InlineData("Central European Standard Time")]
    [InlineData("localtime")]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData(" UTC ")]
    [InlineData(" Europe/Ljubljana")]
    [InlineData("Europe/Ljubljana\n")]
    [InlineData("../etc/passwd")]
    public void A_zone_that_is_not_schedule_utc_or_iana_shape_is_refused(string zone)
    {
        var json = $$"""{"kind":"daily-local-time","timeZone":{{JsonSerializer.Serialize(zone)}},"times":["09:00"]}""";

        var ex = Assert.Throws<CalendarDefinitionException>(() => Occurrence(json));

        Assert.Equal(
            [$"$.timeZone: '{zone}' is not a zone id: use \"schedule\", \"UTC\", or an IANA id such as Europe/Ljubljana."],
            ex.Problems
        );
    }

    [Theory]
    [InlineData("Area/Location")]
    [InlineData("America/Argentina")]
    public void An_unknown_or_directory_iana_zone_is_refused_without_throwing(string zone)
    {
        var json = $$"""{"kind":"daily-local-time","timeZone":"{{zone}}","times":["09:00"]}""";

        var ex = Assert.Throws<CalendarDefinitionException>(() => Occurrence(json));

        Assert.Equal([$"$.timeZone: '{zone}' is not a zone this host knows."], ex.Problems);
    }

    [Fact]
    public void A_duplicate_member_name_is_refused()
    {
        var ex = Assert.Throws<CalendarDefinitionException>(() =>
            Occurrence("""{"kind":"daily-local-time","times":["09:00"],"times":["10:00"]}""")
        );

        Assert.Single(ex.Problems);
        Assert.StartsWith("$: the definition cannot be read:", ex.Problems[0], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(
        """{"kind":"daily-local-time","times":["09:00"],"description":"\ud800"}""",
        "$.description: text holds half of a surrogate pair."
    )]
    [InlineData("""{"kind":"daily-local-time","times":["\udc00"]}""", "$.times[0]: text holds half of a surrogate pair.")]
    [InlineData("""{"kind":"daily-local-time","times":["09:00"],"\ud800":1}""", "$: text holds half of a surrogate pair.")]
    [InlineData(
        """{"kind":"weekly-availability","dateOverrides":{"\ud800":[]}}""",
        "$.dateOverrides: text holds half of a surrogate pair."
    )]
    public void A_lone_surrogate_is_reported_at_its_path_without_escaping(string json, string expected)
    {
        var role = json.Contains("weekly-availability", StringComparison.Ordinal) ? CalendarRole.Availability : CalendarRole.Occurrence;

        var ex = Assert.Throws<CalendarDefinitionException>(() => CalendarDefinition.Compile(role, json));

        Assert.Contains(expected, ex.Problems);
    }

    [Fact]
    public void Nesting_up_to_sixteen_levels_compiles_and_seventeen_is_refused()
    {
        // Each union wrapper adds 2 levels ({ and "of":[); daily-local-time adds 2 ({ and "times":[).
        static string Nested(int unions)
        {
            var inner = """{"kind":"daily-local-time","times":["09:00"]}""";
            for (var i = 0; i < unions; i++)
            {
                inner = $$"""{"kind":"union","of":[{{inner}}]}""";
            }
            return inner;
        }

        // Depth 9: intersection over union over weekly-availability rules.
        var composed = Availability($$"""{"kind":"intersection","of":[{"kind":"union","of":[{{OfficeHours}}]}]}""");
        Assert.Equal(new CalendarWindow(Utc(1, 4, 8), Utc(1, 4, 11)), WindowAt(composed, Utc(1, 4, 6)));

        // Depth 16 passes (7 union wrappers = 14 + 2 for daily-local-time); depth 18 fails (8 union wrappers).
        Assert.NotNull(Occurrence(Nested(7)));
        var ex = Assert.Throws<CalendarDefinitionException>(() => Occurrence(Nested(8)));
        Assert.StartsWith("$: the definition cannot be read:", ex.Problems[0], StringComparison.Ordinal);
    }

    [Fact]
    public void A_definition_whose_stored_canonical_form_exceeds_the_byte_limit_is_refused()
    {
        // Eleven operands each holding 512 raw UTF-8 emoji sit well under 64 KB as sent, then expand past 64 KB when escaped.
        var emoji = string.Concat(Enumerable.Repeat("\U0001F600", 512));
        var operand = $$"""{"kind":"daily-local-time","description":"{{emoji}}","times":["09:00"]}""";
        var json = $$"""{"kind":"union","of":[{{string.Join(",", Enumerable.Repeat(operand, 11))}}]}""";

        Assert.True(System.Text.Encoding.UTF8.GetByteCount(json) < CalendarDefinition.MaxBytes);
        var ex = Assert.Throws<CalendarDefinitionException>(() => Occurrence(json));

        Assert.Single(ex.Problems);
        Assert.Matches(@"^\$: the definition is \d+ bytes as stored; the limit is 65536\.$", ex.Problems[0]);
    }

    [Theory]
    [InlineData("week", 6, null, 5)]
    [InlineData("week", 2, "\"Monday\",\"Monday\"", 1)]
    [InlineData("month", 24, null, 23)]
    [InlineData("month", 11, "\"Sunday\",\"Monday\"", 10)]
    [InlineData("month", 10, "\"Monday\",\"Thursday\"", 9)]
    [InlineData("month", 16, "\"Saturday\",\"Sunday\",\"Monday\"", 15)]
    [InlineData("quarter", 15, "\"Monday\"", 14)]
    [InlineData("quarter", 28, "\"Monday\",\"Tuesday\"", 27)]
    public void An_unreachable_business_day_nth_is_refused(string period, int nth, string? days, int max)
    {
        var daysField = days is null ? "" : $$""" "businessDays":[{{days}}],""";
        var json = $$"""{"kind":"business-day","select":"first","period":"{{period}}",{{daysField}}"nth":{{nth}},"time":"09:00"}""";

        var ex = Assert.Throws<CalendarDefinitionException>(() => Occurrence(json));

        Assert.Equal([$"$.nth: nth is at most {max} here: no {period} holds more of these weekdays."], ex.Problems);
    }

    [Theory]
    [InlineData("week", 5, null)]
    [InlineData("month", 23, null)]
    [InlineData("month", 10, "\"Sunday\",\"Monday\"")]
    [InlineData("month", 9, "\"Monday\",\"Thursday\"")]
    // A 31-day month that opens on a Saturday holds five of each of its first three weekdays.
    [InlineData("month", 15, "\"Saturday\",\"Sunday\",\"Monday\"")]
    [InlineData("quarter", 14, "\"Monday\"")]
    [InlineData("quarter", 27, "\"Monday\",\"Tuesday\"")]
    [InlineData("year", 31, "\"Monday\"")]
    public void A_reachable_business_day_nth_compiles(string period, int nth, string? days)
    {
        var daysField = days is null ? "" : $$""" "businessDays":[{{days}}],""";
        var json = $$"""{"kind":"business-day","select":"first","period":"{{period}}",{{daysField}}"nth":{{nth}},"time":"09:00"}""";

        Assert.NotNull(Occurrence(json));
    }

    [Fact]
    public void Overrides_and_exclusions_at_the_end_of_the_calendar_evaluate_without_overflow()
    {
        var overrideOpen = Availability(
            """{"kind":"weekly-availability","timeZone":"UTC","dateOverrides":{"9999-12-31":[["09:00","17:00"]]}}"""
        );
        var overrideFullDay = Availability(
            """{"kind":"weekly-availability","timeZone":"UTC","dateOverrides":{"9999-12-31":[["00:00","24:00"]]}}"""
        );
        var overrideOvernight = Availability(
            """{"kind":"weekly-availability","timeZone":"UTC","dateOverrides":{"9999-12-31":[["22:00","02:00"]]}}"""
        );
        var overrideClosed = Availability("""{"kind":"weekly-availability","timeZone":"UTC","dateOverrides":{"9999-12-31":[]}}""");
        var excludedOverride = Availability(
            """{"kind":"weekly-availability","timeZone":"UTC","dateOverrides":{"2027-01-04":[["09:00","17:00"]]},"excludedRanges":[{"from":"2027-01-01","to":"9999-12-31"}]}"""
        );
        var excludedWeekly = Availability(
            """{"kind":"weekly-availability","timeZone":"UTC","weekly":[{"days":["Monday"],"windows":[["09:00","17:00"]]}],"excludedRanges":[{"from":"2027-01-01","to":"9999-12-31"}]}"""
        );

        Assert.Equal(new CalendarWindow(Utc(12, 31, 9, year: 9999), Utc(12, 31, 17, year: 9999)), WindowAt(overrideOpen, Utc(1, 1, 0)));
        Assert.Equal(
            new CalendarWindow(Utc(12, 31, 0, year: 9999), DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc)),
            WindowAt(overrideFullDay, Utc(1, 1, 0))
        );
        Assert.Equal(
            new CalendarWindow(Utc(12, 31, 22, year: 9999), DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc)),
            WindowAt(overrideOvernight, Utc(1, 1, 0))
        );
        Assert.Null(WindowAt(overrideClosed, Utc(1, 1, 0)));
        Assert.Null(WindowAt(excludedOverride, Utc(1, 1, 0)));
        var ex = Assert.Throws<CalendarClosedException>(() => WindowAt(excludedWeekly, Utc(1, 1, 0)));
        Assert.Contains("close the calendar", ex.Message, StringComparison.Ordinal);
    }

    private const string Mornings =
        """{"kind":"weekly-availability","timeZone":"UTC","weekly":[{"days":["Monday","Tuesday","Wednesday","Thursday","Friday"],"windows":[["09:00","12:00"]]}]}""";

    private const string Afternoons =
        """{"kind":"weekly-availability","timeZone":"UTC","weekly":[{"days":["Monday","Tuesday","Wednesday","Thursday","Friday"],"windows":[["13:00","17:00"]]}]}""";

    // Every afternoon is cut away but that of Wednesday 2027-03-03, so from the day after it never opens again.
    private const string AfternoonsCutAway = $$"""
        {"kind":"subtraction","from":{{Afternoons}},
         "minus":{"kind":"weekly-availability","timeZone":"UTC",
                  "weekly":[{"days":["Sunday","Monday","Tuesday","Wednesday","Thursday","Friday","Saturday"],"windows":[["00:00","24:00"]]}],
                  "dateOverrides":{"2027-03-03":[]} } }
        """;

    private const string MorningsAndAfternoonsAtOnce = $$"""{"kind":"intersection","of":[{{Mornings}},{{Afternoons}}]}""";

    private const string ExcludedForGood =
        """{"kind":"weekly-availability","timeZone":"UTC","weekly":[{"days":["Monday"],"windows":[["09:00","17:00"]]}],"excludedRanges":[{"from":"2027-01-01","to":"9999-12-31"}]}""";

    [Theory]
    [InlineData(AfternoonsCutAway)]
    [InlineData(MorningsAndAfternoonsAtOnce)]
    [InlineData(ExcludedForGood)]
    public void A_union_passes_over_a_closed_part_and_answers_from_an_open_one(string closedPart)
    {
        // Monday 2027-03-08 10:00 UTC is inside the morning window, whichever side the closed part is on.
        var morning = new CalendarWindow(Utc(3, 8, 9), Utc(3, 8, 12));

        Assert.Equal(morning, WindowAt(Availability($$"""{"kind":"union","of":[{{Mornings}},{{closedPart}}]}"""), Utc(3, 8, 10)));
        Assert.Equal(morning, WindowAt(Availability($$"""{"kind":"union","of":[{{closedPart}},{{Mornings}}]}"""), Utc(3, 8, 10)));
    }

    [Fact]
    public void A_subtraction_of_a_part_closed_for_good_cuts_nothing()
    {
        var subtraction = Availability($$"""{"kind":"subtraction","from":{{Mornings}},"minus":{{ExcludedForGood}}}""");

        Assert.Equal(new CalendarWindow(Utc(3, 8, 9), Utc(3, 8, 12)), WindowAt(subtraction, Utc(3, 8, 10)));
    }

    [Fact]
    public void A_union_of_closed_parts_is_closed_as_its_first_part_is()
    {
        var union = Availability($$"""{"kind":"union","of":[{{ExcludedForGood}},{{AfternoonsCutAway}}]}""");

        var ex = Assert.Throws<CalendarClosedException>(() => WindowAt(union, Utc(3, 8, 10)));

        Assert.Contains("close the calendar", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(AfternoonsCutAway, "subtraction")]
    [InlineData(MorningsAndAfternoonsAtOnce, "intersection")]
    public void A_subtraction_or_intersection_with_nothing_left_is_closed_and_says_how_far_it_looked(string json, string kind)
    {
        var ex = Assert.Throws<CalendarClosedException>(() => WindowAt(Availability(json), Utc(3, 8, 10)));

        Assert.Equal(
            $"The {kind} availability has no open window within 1100 days or 10000 windows of 2027-03-08T10:00:00.0000000Z; the operands do not open together.",
            ex.Message
        );
    }

    [Fact]
    public void A_preview_reports_a_closed_calendar_as_an_evaluation_failure_with_the_calendar_s_own_message()
    {
        var ex = Assert.Throws<ScheduleEvaluationException>(() =>
            ScheduleEvaluator.Preview(() => WindowAt(Availability(ExcludedForGood), Utc(3, 8, 10)))
        );

        Assert.Equal("No open window within 1100 days of 2027-03-08T10:00:00.0000000Z; the exclusions close the calendar.", ex.Message);
    }

    [Fact]
    public void A_preview_keeps_an_unpublished_calendar_s_exception_and_a_failure_that_is_not_the_source_s()
    {
        // An unpublished calendar is answered as a conflict and a cancelled preview as cancelled: neither is an evaluation failure.
        var unpublished = new CalendarUnavailableException("The calendar 'pay-days' has no published version.");
        var cancelled = new OperationCanceledException();

        Assert.Same(
            unpublished,
            Assert.Throws<CalendarUnavailableException>(() => ScheduleEvaluator.Preview<int>(() => throw unpublished))
        );
        Assert.Same(cancelled, Assert.Throws<OperationCanceledException>(() => ScheduleEvaluator.Preview<int>(() => throw cancelled)));
    }

    [Fact]
    public void A_subtraction_answers_its_last_piece_until_that_piece_has_passed()
    {
        Assert.Equal(new CalendarWindow(Utc(3, 3, 13), Utc(3, 3, 17)), WindowAt(Availability(AfternoonsCutAway), Utc(3, 1, 10)));
    }

    [Fact]
    public void A_union_of_occurrence_sources_passes_over_a_closed_source()
    {
        // 09:00 in Ljubljana is 08:00 UTC in March.
        var daily = """{"kind":"daily-local-time","times":["09:00"]}""";
        var closed = $$"""{"kind":"at-opening","availability":{{ExcludedForGood}}}""";

        Assert.Equal(Utc(3, 9, 8), NextAfter(Occurrence($$"""{"kind":"union","of":[{{closed}},{{daily}}]}"""), Utc(3, 8, 10)));
        Assert.Contains(
            "close the calendar",
            Assert.Throws<CalendarClosedException>(() => NextAfter(Occurrence(closed), Utc(3, 8, 10))).Message,
            StringComparison.Ordinal
        );
    }
}
