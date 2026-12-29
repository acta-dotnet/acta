using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Acta.Tests.Abstractions;

/// <summary>Keys are stored with jobs, so an expected text here that has shipped never changes.</summary>
public sealed class ActaKeyTests
{
    private const string Ljubljana = "Europe/Ljubljana";
    private static readonly DateOnly Day = new(2026, 12, 29);

    // Half past midnight on the first of January in Ljubljana.
    private static readonly DateTimeOffset NewYear = new(2026, 12, 31, 23, 30, 0, TimeSpan.Zero);

    [Fact]
    public void A_key_is_its_segments_joined_by_colons()
    {
        var id = new Guid("5F0C2D1E-7B1A-4C55-9E0B-0A1B2C3D4E5F");

        Assert.Equal("process-order:1042", ActaKey.From("process-order", 1042));
        Assert.Equal("acme:invoice:42", ActaKey.From("acme", "invoice", 42));
        Assert.Equal("sync-product:P-42:3", ActaKey.From("sync-product", "P-42", 3));
        Assert.Equal("reconcile-day:north:2026-12-29", ActaKey.From("reconcile-day", "north", Day));
        Assert.Equal("payment:5f0c2d1e-7b1a-4c55-9e0b-0a1b2c3d4e5f", ActaKey.From("payment", id));
        Assert.Equal("k:-42:0:7:-3:4000000000:x", ActaKey.From("k", -42, 0L, (byte)7, (short)-3, 4_000_000_000u, 'x'));
        Assert.Equal("k:00000000-0000-0000-0000-000000000000", ActaKey.From("k", Guid.Empty));
        Assert.Equal("welcome", ActaKey.From("welcome"));
    }

    /// <summary>What a value means is the application's: zero, an empty Guid and the first day are segments like any other.</summary>
    [Fact]
    public void A_value_is_a_segment_whatever_it_means()
    {
        Assert.Equal("k:0:00000000-0000-0000-0000-000000000000:0001-01-01", ActaKey.From("k", 0, Guid.Empty, DateOnly.MinValue));
        Assert.Equal("k:-9223372036854775808:9223372036854775807", ActaKey.From("k", long.MinValue, long.MaxValue));
        Assert.Equal(
            "k:0001-01-01T00:00:00Z:9999-12-31T23:59:59.9999999Z",
            ActaKey.From("k", DateTimeOffset.MinValue, DateTimeOffset.MaxValue)
        );
        Assert.Equal("invoice:sys.x", ActaKey.From("invoice", "sys.x"));
    }

    /// <summary>A stream gives the key and the name its bytes give, read from where it stands; one with nothing left is refused.</summary>
    [Fact]
    public async Task Content_read_from_a_stream_makes_the_key_its_bytes_make()
    {
        var ct = TestContext.Current.CancellationToken;
        byte[] file = [0x41, 0x63, 0x74, 0x61, 0x00, 0xFF];
        using var stream = new MemoryStream(file);
        using var again = new MemoryStream(file);

        Assert.Equal(ActaKey.From("import-file").Hashed(file), await ActaKey.From("import-file").HashedAsync(stream, ct));
        Assert.Equal(ActaName.Hashed(file), await ActaName.HashedAsync(again, ct));
        // Any tool makes the same key from the file's SHA-256 in lowercase hex.
        Assert.Equal(
            ActaKey.From("import-file").Hashed(file),
            ActaKey.From("import-file", Convert.ToHexStringLower(SHA256.HashData(file)))
        );

        // The first call read the stream to its end, so it holds nothing to hash.
        await Assert.ThrowsAsync<ArgumentException>(() => ActaKey.From("import-file").HashedAsync(stream, ct));
        await Assert.ThrowsAsync<ArgumentNullException>(() => ActaKey.From("import-file").HashedAsync(null!, ct));
    }

    /// <summary>TryParse takes what From takes, gives the same key, and answers false where From throws.</summary>
    [Fact]
    public void TryParse_takes_what_From_takes_and_gives_the_same_key()
    {
        string?[] texts =
        [
            "process-order:1042",
            "  padded  ",
            "ORDER#42",
            "invoice:42\u200B",
            new string('k', ActaKey.MaxLength),
            null,
            "",
            "   ",
            "\u200B",
            "sys.retention",
            "SYS.x",
            "\uFEFFsys.x",
            "a\tb",
            "line\u2028break",
            "half-\uD83D",
            "halves-\uD83D\u200B\uDE00",
            new string('k', ActaKey.MaxLength + 1),
        ];

        foreach (var text in texts)
        {
            var refused = Record.Exception(() => ActaKey.From(text));

            Assert.Equal(refused is null, ActaKey.TryParse(text, out var read));
            Assert.Equal(refused is null ? ActaKey.From(text) : default, read);
        }

        Assert.True(ActaKey.TryParse(" process-order:1042 ", out var key));
        Assert.Equal("process-order:1042", key);
        Assert.False(ActaKey.TryParse("sys.retention", out _));
        Assert.False(ActaKey.TryParse(null, out _));
    }

    /// <summary>A nullable character converts as a character does, where it would otherwise give its number.</summary>
    [Fact]
    public void A_character_is_a_segment_nullable_or_not()
    {
        char? letter = 'A';
        char? noLetter = null;

        Assert.Equal("row:A", ActaKey.From("row", 'A'));
        Assert.Equal("row:A", ActaKey.From("row", letter));
        Assert.NotEqual(ActaKey.From("row", 65), ActaKey.From("row", letter));
        Assert.Throws<ArgumentNullException>(() => ActaKey.From("row", noLetter));
    }

    [Fact]
    public void An_instant_is_written_in_utc_with_the_fraction_it_has()
    {
        var midnight = new DateTimeOffset(2026, 12, 29, 0, 0, 0, TimeSpan.Zero);

        Assert.Equal("k:2026-12-29T00:00:00Z", ActaKey.From("k", midnight));
        Assert.Equal("k:2026-12-29T00:00:00Z", ActaKey.From("k", midnight.ToOffset(TimeSpan.FromMinutes(345))));
        Assert.Equal("k:2026-12-29T00:00:00.1Z", ActaKey.From("k", midnight.AddMilliseconds(100)));
        Assert.Equal("k:2026-12-29T00:00:00.0000001Z", ActaKey.From("k", midnight.AddTicks(1)));
    }

    [Fact]
    public void A_segment_is_trimmed_and_otherwise_stays_as_given()
    {
        Assert.Equal("A-1:B 2", ActaKey.From(" A-1 ", "B 2"));
        Assert.Equal("invoice:42", ActaKey.From("invoice", "\t42\r\n"));
        Assert.Equal("Acme:Order-1", ActaKey.From("Acme", "Order-1"));
        Assert.Equal("Hall 2:Привет", ActaKey.From("Hall 2", "Привет"));
        Assert.Equal(ActaKey.From("a:b", "c"), ActaKey.From("a", "b:c"));
        // One letter composed and the same letter with a combining mark: nothing is normalized.
        Assert.NotEqual(ActaKey.From("\u00E9"), ActaKey.From("e\u0301"));
    }

    /// <summary>
    /// White space is a fixed list, which leaves a key at its ends and stays inside it. A zero-width space is not on it,
    /// so it stays wherever it stands, and a control character is refused wherever it stands but at an end it is
    /// trimmed from.
    /// </summary>
    [Fact]
    public void White_space_is_one_list_on_every_runtime()
    {
        Assert.Equal("a", ActaKey.From("\u00A0a\u2028"));
        Assert.Equal("a:b", ActaKey.From("\u3000a\u2003", "\u1680b\u205F"));
        Assert.Equal("a", ActaKey.From("a\u0085"));
        Assert.Equal("a\u00A0b", ActaKey.From("a\u00A0b"));
        Assert.Equal("a\u2028b", ActaKey.From("a\u2028b"));
        Assert.Equal("\u200Ba\u200B", ActaKey.From("\u200Ba\u200B"));
        Assert.Throws<ArgumentException>(() => ActaKey.From("a\u0085b"));
        Assert.Throws<ArgumentException>(() => ActaKey.From("a\u007Fb"));
        Assert.Throws<ArgumentException>(() => ActaKey.From("a\u009Fb"));
        Assert.Throws<ArgumentException>(() => ActaKey.From("order").Hashed("\u3000\u2028"));
        Assert.Equal(70, ActaKey.From("order").Hashed("\u200B").ToString().Length);
        Assert.Equal("k:2026-12-31", ActaKey.From("k").PerDay("\u00A0UTC\u3000", NewYear));
        Assert.Throws<ArgumentException>(() => ActaKey.From("k").PerDay("\u200BUTC", NewYear));
    }

    /// <summary>
    /// A key is an identity, so nothing but white space leaves it: a <c>-</c>, <c>.</c>, <c>_</c> or <c>:</c> at an end of
    /// the key stays, as it does in a key passed as a plain text, and the key of -5 is not the key of 5.
    /// </summary>
    [Theory]
    [InlineData(".invoice:42:")]
    [InlineData("_tmp_")]
    [InlineData("-5")]
    [InlineData("::1")]
    [InlineData("a._-.b")]
    [InlineData("V1StGXR8_Z5jdHi6B-my_")]
    [InlineData("-")]
    [InlineData(":")]
    public void A_key_keeps_a_delimiter_at_its_ends(string text)
    {
        Assert.Equal(text, ActaKey.From(text));
        Assert.Equal(text, ActaKey.From($"  {text}\t"));
        Assert.True(ActaKey.TryParse(text, out var parsed));
        Assert.Equal(text, parsed);
        Assert.Equal(text, JsonSerializer.Deserialize<ActaKey>(JsonSerializer.Serialize(text)));
    }

    [Fact]
    public void A_segment_keeps_a_delimiter_at_its_ends()
    {
        Assert.Equal("invoice::42", ActaKey.From("invoice:", 42));
        Assert.Equal("customer:-5", ActaKey.From("customer", -5));
        Assert.Equal("-5", ActaKey.From(-5));
        Assert.Equal("host:::1", ActaKey.From("host", "::1"));
        Assert.Equal("a:-:b", ActaKey.From("a", "-", "b"));
        Assert.Equal("x_:2026-12", ActaKey.From("x_").PerMonth(new DateOnly(2026, 12, 30)));
    }

    [Fact]
    public void A_key_that_just_fits_is_taken_and_one_character_more_is_refused()
    {
        var longest = new string('x', ActaKey.MaxLength - 4);
        Assert.Equal($"a:b:{longest}", ActaKey.From("a", "b", longest));
        Assert.Equal(ActaKey.MaxLength, ActaKey.From("a", "b", longest).ToString().Length);

        var refused = Assert.Throws<ArgumentException>(() => ActaKey.From("a", "bc", longest));
        Assert.Contains((ActaKey.MaxLength + 1).ToString(CultureInfo.InvariantCulture), refused.Message, StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => ActaKey.From("a", "b", longest, "c"));
    }

    /// <summary>A key past its length is refused with the length it would have, however far past, and before its prefix is read.</summary>
    [Fact]
    public void A_key_past_its_length_is_refused_with_the_length_it_would_have()
    {
        var full = new string('x', ActaKey.MaxLength);

        var refused = Assert.Throws<ArgumentException>(() => ActaKey.From("a", full, full));
        Assert.Equal("first", refused.ParamName);
        Assert.StartsWith("Key length 259 exceeds the 128-char limit.", refused.Message, StringComparison.Ordinal);
        Assert.StartsWith(
            "Key length 134 ",
            Assert.Throws<ArgumentException>(() => ActaKey.From("sys.a", full)).Message,
            StringComparison.Ordinal
        );
        // A segment that is too long by itself is refused as that segment.
        Assert.Equal("more", Assert.Throws<ArgumentException>(() => ActaKey.From("a", full + "x")).ParamName);
        Assert.False(ActaKey.TryParse(full + "x", out _));
    }

    /// <summary>A segment left out would give every job of the kind one key, and all but the first would never run.</summary>
    [Fact]
    public void A_null_or_blank_segment_is_refused_however_it_is_passed()
    {
        string? noText = null;
        int? noNumber = null;
        Guid? noId = null;

        Assert.Throws<ArgumentNullException>(() => ActaKey.From("order", null!));
        Assert.Throws<ArgumentNullException>(() => ActaKey.From("order", default!));
        Assert.Throws<ArgumentNullException>(() => ActaKey.From("order", default(ActaSegment)));
        Assert.Throws<ArgumentNullException>(() => ActaKey.From("order", new ActaSegment[1]));
        Assert.Throws<ArgumentNullException>(() => ActaKey.From("order", noText));
        Assert.Throws<ArgumentNullException>(() => ActaKey.From("order", noNumber));
        Assert.Throws<ArgumentNullException>(() => ActaKey.From("order", 7, noId));
        Assert.Throws<ArgumentNullException>(() => ActaKey.From(noText, 7));
        Assert.Throws<ArgumentException>(() => ActaKey.From("order", " \t"));
        Assert.Throws<ArgumentException>(() => ActaKey.From("", 7));
        Assert.Throws<ArgumentNullException>(() => ActaKey.From("order").Hashed("a", null!));
        Assert.Throws<ArgumentNullException>(() => ActaKey.From("order").Hashed(noText));
        Assert.Throws<ArgumentException>(() => ActaKey.From("order").Hashed("a", " "));
        Assert.Throws<ArgumentException>(() => ActaKey.From("order").Hashed(""));
    }

    [Theory]
    [InlineData("4\t2")]
    [InlineData("4\n2")]
    [InlineData("4\02")]
    public void A_control_character_inside_a_segment_is_refused(string text)
    {
        Assert.Throws<ArgumentException>(() => ActaKey.From("invoice", text));
        Assert.Throws<ArgumentException>(() => ActaKey.From(text));
    }

    [Fact]
    public void Half_a_surrogate_pair_is_refused()
    {
        Assert.Throws<ArgumentException>(() => ActaKey.From("invoice", "\uD83D"));
        Assert.Throws<ArgumentException>(() => ActaKey.From("\uD83D"));
    }

    [Theory]
    [InlineData("sys.retention")]
    [InlineData("SYS.x")]
    [InlineData(" Sys.x")]
    public void A_key_under_sys_is_refused(string first)
    {
        Assert.Equal("first", Assert.Throws<ArgumentException>(() => ActaKey.From(first, 1)).ParamName);
        Assert.Equal("first", Assert.Throws<ArgumentException>(() => ActaKey.From(first)).ParamName);
    }

    /// <summary>
    /// The prefix is the four characters <c>sys.</c> in either case of its letters. The long s is no s, whatever a
    /// casing table says, and a later segment under the prefix is no prefix of the key.
    /// </summary>
    [Fact]
    public void Only_the_prefix_itself_is_reserved()
    {
        Assert.Equal("sys", ActaKey.From("sys"));
        Assert.Equal("sysx", ActaKey.From("sysx"));
        Assert.Equal("sys:x", ActaKey.From("sys", "x"));
        Assert.Equal("sys:.x", ActaKey.From("sys", ".x"));
        Assert.Equal("a:sys.x", ActaKey.From("a", "sys.x"));
        Assert.Equal("\u017Fys.x", ActaKey.From("\u017Fys.x"));
        Assert.Equal("sy\u017F.x", ActaKey.From("sy\u017F.x"));
        Assert.Throws<ArgumentException>(() => ActaKey.From("sys."));
        Assert.Throws<ArgumentException>(() => ActaKey.From("sYs.x"));
    }

    /// <summary>
    /// Every UTF-16 code unit, inside a key, at either end, in each place of the reserved prefix and as a segment of its
    /// own, is taken or refused as it was in 1.1.1, on every runtime and in every globalization mode. Keys are stored,
    /// so this hash is never updated: a run that fails found a change to the key rule, or a table of the runtime's that
    /// the rule reads, and that is undone.
    /// </summary>
    [Fact]
    public void Every_character_is_taken_or_refused_as_it_was_in_1_1_1()
    {
        static string Units(string key) => string.Concat(key.Select(c => ((int)c).ToString("X4", CultureInfo.InvariantCulture)));
        static string Parsed(string text) => ActaKey.TryParse(text, out var key) ? "T" + Units(key) : "R";
        static string Joined(string segment)
        {
            try
            {
                return "T" + Units(ActaKey.From("a", segment, "b"));
            }
            catch (ArgumentException)
            {
                return "R";
            }
        }

        var keys = new StringBuilder();
        for (var i = 0; i <= char.MaxValue; i++)
        {
            var c = (char)i;
            string[] answers =
            [
                Parsed("a" + c + "b"),
                Parsed(c + "ab"),
                Parsed("ab" + c),
                Parsed(c + "ys.x"),
                Parsed("s" + c + "s.x"),
                Parsed("sy" + c + ".x"),
                Parsed("sys" + c + "x"),
                Joined(c.ToString()),
            ];
            keys.Append(i.ToString("X4", CultureInfo.InvariantCulture)).Append('=').AppendJoin('|', answers).Append('\n');
        }

        Assert.Equal(
            "fcd65b49da674a74bf20972eabe51ffa4f560a080abaadac2433cb57ad277569",
            Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(keys.ToString())))
        );
    }

    [Fact]
    public void Every_call_checks_the_whole_key()
    {
        var month = ActaKey.From(new string('n', 55)).Hashed("x").PerMonth(Day);

        Assert.Equal(128, ActaKey.From(new string('n', 126), 1).ToString().Length);
        Assert.Throws<ArgumentException>(() => ActaKey.From(new string('n', 127), 1));
        Assert.Equal(128, month.ToString().Length);
        Assert.Throws<ArgumentException>(() => ActaKey.From(new string('n', 56)).Hashed("x").PerMonth(Day));
        Assert.Equal(128, ActaKey.From(new string('n', 63)).Hashed("x").ToString().Length);
        Assert.Throws<ArgumentException>(() => ActaKey.From(new string('n', 64)).Hashed("x"));
        // Two UTF-16 units each, as string.Length counts them.
        Assert.Equal(128, ActaKey.From(string.Concat(Enumerable.Repeat("\U0001F600", 64))).ToString().Length);
        Assert.Throws<ArgumentException>(() => ActaKey.From(string.Concat(Enumerable.Repeat("\U0001F600", 65))));
    }

    [Fact]
    public void A_key_is_a_segment_of_another_and_becomes_a_text_where_one_is_asked_for()
    {
        var order = ActaKey.From("acme", "order", 7);
        string text = order;

        Assert.Equal("acme:order:7:payment", ActaKey.From(order, "payment"));
        Assert.Equal("acme:order:7:reminder:2026-12", ActaKey.From(order, "reminder").PerMonth(Day));
        Assert.Equal("retry:acme:order:7:3", ActaKey.From("retry", order, 3));
        Assert.Equal("acme:order:7", text);
        Assert.Equal("acme:order:7", $"{order}");
        Assert.True(order == "acme:order:7");
        Assert.Equal("acme:order:7", new EnqueueJobRequest("shop", "ship", IdempotencyKey: order).IdempotencyKey);
    }

    [Fact]
    public void Two_keys_are_equal_when_their_texts_are()
    {
        var key = ActaKey.From("invoice", 42);

        Assert.Equal(key, ActaKey.From("invoice", "42"));
        Assert.Equal(key, ActaKey.From("invoice:42"));
        Assert.Equal(key.GetHashCode(), ActaKey.From("invoice:42").GetHashCode());
        Assert.NotEqual(key, ActaKey.From("Invoice", 42));
    }

    /// <summary>A key in a job's input or a variable comes back as the same key, where it would otherwise be stored as nothing.</summary>
    [Fact]
    public void A_key_is_stored_in_json_as_its_text()
    {
        var key = ActaKey.From("invoice", 42).PerMonth(Day);
        var stored = JsonSerializer.Serialize(new Holder(key, null));

        Assert.Equal("""{"Key":"invoice:42:2026-12","Other":null}""", stored);
        Assert.Equal(key, JsonSerializer.Deserialize<Holder>(stored)!.Key);
        Assert.Null(JsonSerializer.Deserialize<Holder>(stored)!.Other);
        Assert.Equal(key, JsonSerializer.Deserialize<Holder>("""{"Key":"invoice:42","Other":"invoice:42:2026-12"}""")!.Other);
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<Holder>("""{"Key":"sys.x","Other":null}"""));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<Holder>("""{"Key":{},"Other":null}"""));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<Holder>("""{"Key":null,"Other":null}"""));
        Assert.Throws<InvalidOperationException>(() => JsonSerializer.Serialize(new Holder(default, null)));
    }

    private sealed record Holder(ActaKey Key, ActaKey? Other);

    /// <summary>An empty key that became a null text would store its job without one, and nothing would deduplicate it.</summary>
    [Fact]
    public void An_empty_key_never_becomes_a_text()
    {
        ActaKey empty = default;
        ActaKey? none = null;

        Assert.Throws<InvalidOperationException>(() => (string)empty);
        Assert.Throws<InvalidOperationException>(() => empty.ToString());
        Assert.Throws<InvalidOperationException>(() => $"{empty}");
        Assert.Throws<InvalidOperationException>(() => "prefix:" + empty);
        Assert.Throws<InvalidOperationException>(() => ActaKey.From(empty, 1));
        Assert.Throws<InvalidOperationException>(() => empty.PerDay());
        Assert.Throws<InvalidOperationException>(() => empty.Hashed("x"));
        Assert.Throws<ArgumentNullException>(() => new JobEnqueueOptionsBuilder().IdempotencyKey(none!));
    }

    [Theory]
    [InlineData("2026-12-29", "2026-12", "2026-W53")]
    [InlineData("2027-01-02", "2027-01", "2026-W53")]
    [InlineData("2027-01-04", "2027-01", "2027-W01")]
    [InlineData("2024-12-30", "2024-12", "2025-W01")]
    [InlineData("2028-02-29", "2028-02", "2028-W09")]
    [InlineData("1969-12-31", "1969-12", "1970-W01")]
    [InlineData("0001-01-01", "0001-01", "0001-W01")]
    [InlineData("9999-12-31", "9999-12", "9999-W52")]
    public void A_day_a_month_and_an_iso_week_each_have_one_key(string day, string month, string week)
    {
        var date = DateOnly.ParseExact(day, "O", CultureInfo.InvariantCulture);
        var key = ActaKey.From("invoice", 42);

        Assert.Equal($"invoice:42:{day}", key.PerDay(date));
        Assert.Equal(ActaKey.From("invoice", 42, date), key.PerDay(date));
        Assert.Equal($"invoice:42:{month}", key.PerMonth(date));
        Assert.Equal($"invoice:42:{week}", key.PerWeek(date));
    }

    [Theory]
    [InlineData("UTC", "2026-12-31", "2026-12")]
    [InlineData(Ljubljana, "2027-01-01", "2027-01")]
    [InlineData(" Europe/Ljubljana ", "2027-01-01", "2027-01")]
    [InlineData("America/New_York", "2026-12-31", "2026-12")]
    [InlineData("Asia/Kathmandu", "2027-01-01", "2027-01")]
    public void A_period_is_the_one_it_is_in_the_time_zone(string timeZoneId, string day, string month)
    {
        var date = DateOnly.ParseExact(day, "O", CultureInfo.InvariantCulture);
        var key = ActaKey.From("acme", "invoice", 42);

        Assert.Equal(key.PerDay(date), key.PerDay(timeZoneId, NewYear));
        Assert.Equal(key.PerWeek(date), key.PerWeek(timeZoneId, NewYear));
        Assert.Equal($"acme:invoice:42:{month}", key.PerMonth(timeZoneId, NewYear));
        Assert.Equal(key.PerMonth(date), key.PerMonth(timeZoneId, NewYear.ToOffset(TimeSpan.FromHours(9))));
    }

    /// <summary>A local day has 23 hours in March and 25 in October, and is one day all the same.</summary>
    [Theory]
    [InlineData("2026-03-28T23:00:00Z", "2026-03-29T21:59:59Z", "2026-03-29")]
    [InlineData("2026-10-24T22:00:00Z", "2026-10-25T22:59:59Z", "2026-10-25")]
    public void A_day_on_which_the_clocks_change_has_one_key(string firstInstant, string lastInstant, string day)
    {
        var first = DateTimeOffset.Parse(firstInstant, CultureInfo.InvariantCulture);
        var last = DateTimeOffset.Parse(lastInstant, CultureInfo.InvariantCulture);
        var key = ActaKey.From("invoice", 42);
        var expected = key.PerDay(DateOnly.ParseExact(day, "O", CultureInfo.InvariantCulture));

        Assert.Equal(expected, key.PerDay(Ljubljana, first));
        Assert.Equal(expected, key.PerDay(Ljubljana, last));
        Assert.NotEqual(expected, key.PerDay(Ljubljana, first.AddSeconds(-1)));
        Assert.NotEqual(expected, key.PerDay(Ljubljana, last.AddSeconds(1)));
    }

    /// <summary>Half past two comes twice on the night the clocks go back: two hours in UTC, and one day.</summary>
    [Fact]
    public void An_hour_the_clocks_repeat_is_two_hours()
    {
        var first = new DateTimeOffset(2026, 10, 25, 0, 30, 0, TimeSpan.Zero);
        var key = ActaKey.From("invoice", 42);

        Assert.Equal("invoice:42:2026-10-25T00Z", key.PerHour(first));
        Assert.Equal("invoice:42:2026-10-25T01Z", key.PerHour(first.AddHours(1)));
        Assert.Equal(key.PerDay(Ljubljana, first), key.PerDay(Ljubljana, first.AddHours(1)));
    }

    /// <summary>A Windows id, the server's own zone and a segment passed by mistake are refused, as a schedule refuses them.</summary>
    [Theory]
    [InlineData("Central European Standard Time")]
    [InlineData("localtime")]
    [InlineData("Europe/Nowhere")]
    [InlineData("north")]
    [InlineData("")]
    [InlineData(" ")]
    public void A_time_zone_is_utc_or_an_iana_id(string timeZoneId)
    {
        var key = ActaKey.From("invoice", 42);

        Assert.Equal("timeZoneId", Assert.Throws<ArgumentException>(() => key.PerMonth(timeZoneId)).ParamName);
        Assert.Throws<ArgumentException>(() => key.PerDay(timeZoneId));
        Assert.Throws<ArgumentException>(() => key.PerWeek(timeZoneId));
        Assert.Throws<ArgumentNullException>(() => key.PerDay((string)null!));
    }

    [Theory]
    [InlineData(1, "PT0.0000001S")]
    [InlineData(TimeSpan.TicksPerMillisecond, "PT0.001S")]
    [InlineData(TimeSpan.TicksPerMillisecond * 500, "PT0.5S")]
    [InlineData(TimeSpan.TicksPerMillisecond * 1500, "PT1.5S")]
    [InlineData(TimeSpan.TicksPerSecond * 90, "PT1M30S")]
    [InlineData(TimeSpan.TicksPerMinute * 15, "PT15M")]
    [InlineData(TimeSpan.TicksPerMinute * 60, "PT1H")]
    [InlineData(TimeSpan.TicksPerMinute * 90, "PT1H30M")]
    [InlineData(TimeSpan.TicksPerHour * 2, "PT2H")]
    [InlineData(TimeSpan.TicksPerHour * 24, "P1D")]
    [InlineData(TimeSpan.TicksPerDay * 7, "P7D")]
    [InlineData(
        TimeSpan.TicksPerDay + TimeSpan.TicksPerHour * 2 + TimeSpan.TicksPerMinute * 3 + TimeSpan.TicksPerMillisecond * 4500,
        "P1DT2H3M4.5S"
    )]
    public void A_bucket_names_its_size_and_its_start(long ticks, string size)
    {
        var bucket = TimeSpan.FromTicks(ticks);
        var key = ActaKey.From("k");
        var epoch = DateTimeOffset.UnixEpoch;

        Assert.Equal(ActaKey.From("k", size, epoch), key.PerTimeBucket(bucket, epoch));
        Assert.Equal(ActaKey.From("k", size, epoch), key.PerTimeBucket(bucket, epoch + bucket - TimeSpan.FromTicks(1)));
        Assert.Equal(ActaKey.From("k", size, epoch + bucket), key.PerTimeBucket(bucket, epoch + bucket));
        Assert.Equal(ActaKey.From("k", size, epoch - bucket), key.PerTimeBucket(bucket, epoch.AddTicks(-1)));
        Assert.Equal(ActaKey.From("k", size, epoch - bucket), key.PerTimeBucket(bucket, epoch - bucket));
        Assert.Throws<ArgumentOutOfRangeException>(() => key.PerTimeBucket(-bucket));
        Assert.Throws<ArgumentOutOfRangeException>(() => key.PerTimeBucket(TimeSpan.Zero));
    }

    [Theory]
    [InlineData("10:29:59.9999999", "10:15:00")]
    [InlineData("10:30:00", "10:30:00")]
    [InlineData("10:37:42", "10:30:00")]
    [InlineData("10:44:59.9999999", "10:30:00")]
    [InlineData("10:45:00", "10:45:00")]
    public void A_bucket_holds_its_start_and_not_its_end(string time, string start)
    {
        var at = DateTimeOffset.Parse($"2026-12-31T{time}Z", CultureInfo.InvariantCulture);

        Assert.Equal($"k:PT15M:2026-12-31T{start}Z", ActaKey.From("k").PerTimeBucket(TimeSpan.FromMinutes(15), at));
    }

    [Fact]
    public void A_bucket_shorter_than_a_second_starts_on_a_fraction()
    {
        var half = TimeSpan.FromMilliseconds(500);
        var key = ActaKey.From("k");

        Assert.Equal("k:PT0.5S:2026-12-31T23:30:00Z", key.PerTimeBucket(half, NewYear.AddMilliseconds(200)));
        Assert.Equal("k:PT0.5S:2026-12-31T23:30:00.5Z", key.PerTimeBucket(half, NewYear.AddMilliseconds(700)));
    }

    [Fact]
    public void A_bucket_that_would_begin_before_the_first_instant_is_refused()
    {
        var key = ActaKey.From("k");
        var odd = Assert.Throws<ArgumentOutOfRangeException>(() => key.PerTimeBucket(TimeSpan.FromMinutes(7), DateTimeOffset.MinValue));

        Assert.Equal("size", odd.ParamName);
        Assert.Throws<ArgumentOutOfRangeException>(() => key.PerTimeBucket(TimeSpan.MaxValue, DateTimeOffset.UnixEpoch.AddTicks(-1)));
        Assert.Equal("k:PT15M:0001-01-01T00:00:00Z", key.PerTimeBucket(TimeSpan.FromMinutes(15), DateTimeOffset.MinValue));
        Assert.Equal("k:PT15M:9999-12-31T23:45:00Z", key.PerTimeBucket(TimeSpan.FromMinutes(15), DateTimeOffset.MaxValue));
    }

    [Fact]
    public void An_hour_is_counted_in_utc_and_the_present_is_taken_when_no_instant_is_given()
    {
        var key = ActaKey.From("invoice", 42);
        var before = DateTimeOffset.UtcNow;
        ActaKey[] now = [key.PerHour(), key.PerDay(), key.PerWeek(), key.PerMonth(), key.PerTimeBucket(TimeSpan.FromMinutes(15))];
        var after = DateTimeOffset.UtcNow;

        Assert.Equal("invoice:42:2026-12-31T23Z", key.PerHour(NewYear));
        Assert.Equal("invoice:42:2026-12-31T23Z", key.PerHour(NewYear.ToOffset(TimeSpan.FromMinutes(330)).AddMinutes(29)));
        Assert.Equal("invoice:42:2027-01-01T00Z", key.PerHour(NewYear.AddMinutes(30)));
        Assert.Equal("invoice:42:PT15M:2026-12-31T23:30:00Z", key.PerTimeBucket(TimeSpan.FromMinutes(15), NewYear.AddMinutes(14)));
        // Each call writes its own text, so the same hour or day under two calls is two keys.
        Assert.Equal("invoice:42:PT1H:2026-12-31T23:00:00Z", key.PerTimeBucket(TimeSpan.FromHours(1), NewYear));
        Assert.Equal("invoice:42:P1D:2026-12-31T00:00:00Z", key.PerTimeBucket(TimeSpan.FromDays(1), NewYear));
        Assert.Equal("invoice:42:2026-12-31", key.PerDay(at: NewYear));
        Assert.Contains(now[0], new[] { key.PerHour(before), key.PerHour(after) });
        Assert.Contains(now[1], new[] { key.PerDay(at: before), key.PerDay(at: after) });
        Assert.Contains(now[2], new[] { key.PerWeek(at: before), key.PerWeek(at: after) });
        Assert.Contains(now[3], new[] { key.PerMonth(at: before), key.PerMonth(at: after) });
        Assert.Contains(
            now[4],
            new[] { key.PerTimeBucket(TimeSpan.FromMinutes(15), before), key.PerTimeBucket(TimeSpan.FromMinutes(15), after) }
        );
    }

    /// <summary>The hash is the one the guide's "Computing a hash outside Acta" describes, which any tool recomputes.</summary>
    [Fact]
    public void A_hash_is_made_of_the_parts_exactly_as_given()
    {
        var sync = ActaKey.From("sync");

        Assert.Equal(
            "process-order:3de99b07695020814f8e33b6212a93c86d30aa2e71d0adf39e439f974de98305",
            ActaKey.From("process-order").Hashed("A-1042")
        );
        Assert.Equal("sync:8d93bab675f4c1f0bc7346230d0d3df4bb6ea7326876068a27c651b8038e70d8", sync.Hashed(1, 23));
        Assert.Equal("bb36279232a897b6ac03a9194f403b6ff79905a3071403e66ea828a544481742", ActaName.Hashed("north", 7));
        // The guide's example: a negative number keeps its sign, and an instant is in UTC with the fraction it has.
        var eight = new DateTimeOffset(2026, 12, 29, 8, 0, 0, 250, TimeSpan.FromHours(1));
        var id = new Guid("5F0C2D1E-7B1A-4C55-9E0B-0A1B2C3D4E5F");
        Assert.Equal("-5:5f0c2d1e-7b1a-4c55-9e0b-0a1b2c3d4e5f:2026-12-29T07:00:00.25Z", ActaKey.From(-5, id, eight));
        Assert.Equal("942ae7206257af32c17f65d6b141eb2e50cf4fbb167d046f7a4be3abf00770ce", ActaName.Hashed(-5, id, eight));
        Assert.Equal(sync.Hashed(1, 23).ToString()["sync:".Length..], ActaName.Hashed(1, 23));
        Assert.Equal(
            sync.Hashed("Привет:-7:5f0c2d1e-7b1a-4c55-9e0b-0a1b2c3d4e5f:2026-12-29:2026-12-31T23:30:00.25Z"),
            sync.Hashed("Привет", -7, new Guid("5F0C2D1E-7B1A-4C55-9E0B-0A1B2C3D4E5F"), Day, NewYear.AddMilliseconds(250))
        );
        Assert.NotEqual(sync.Hashed(1, 23), sync.Hashed(12, 3));
        Assert.NotEqual(sync.Hashed("A"), sync.Hashed("a"));
        Assert.NotEqual(sync.Hashed("A"), sync.Hashed("A "));
        Assert.NotEqual(sync.Hashed("a\nb"), sync.Hashed("ab"));
        Assert.Equal(69, sync.Hashed(new string('x', 100_000)).ToString().Length);
        Assert.ThrowsAny<ArgumentException>(() => sync.Hashed("\uD83D"));
        // Parts are joined by colons before they are hashed, so two ids that can both hold one stay apart when only one
        // of them is hashed.
        Assert.Equal(sync.Hashed("a:b", "c"), sync.Hashed("a", "b:c"));
        Assert.NotEqual(ActaKey.From("pay", "123").Hashed("acme:eu"), ActaKey.From("pay", "eu:123").Hashed("acme"));
    }

    [Fact]
    public void Content_is_hashed_as_its_bytes_and_a_text_as_its_utf8()
    {
        byte[] content = [0x25, 0x50, 0x44, 0x46, 0x00, 0xFF];
        byte[]? none = null;
        var file = ActaKey.From("import-file");

        Assert.Equal("import-file:" + Convert.ToHexStringLower(SHA256.HashData(content)), file.Hashed(content));
        Assert.Equal(file.Hashed("Привет"), file.Hashed("Привет"u8));
        Assert.Throws<ArgumentException>(() => file.Hashed(none));
        Assert.Throws<ArgumentException>(() => file.Hashed(Array.Empty<byte>()));
    }

    [Theory]
    [InlineData("tr-TR")]
    [InlineData("ar-SA")]
    [InlineData("fa-IR")]
    [InlineData("sl-SI")]
    [InlineData("th-TH")]
    public void A_key_is_the_same_under_every_culture(string culture)
    {
        var before = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
        try
        {
            var key = ActaKey.From("INVOICE", -42, Day, NewYear);

            Assert.Equal("INVOICE:-42:2026-12-29:2026-12-31T23:30:00Z", key);
            Assert.Equal(key + ":1969-12-31T23Z", key.PerHour(DateTimeOffset.UnixEpoch.AddTicks(-1)));
            Assert.Equal(key + ":2027-01-01", key.PerDay(Ljubljana, NewYear));
            Assert.Equal(key + ":2026-W53", key.PerWeek(Ljubljana, NewYear));
            Assert.Equal(key + ":2027-01", key.PerMonth(Ljubljana, NewYear));
            Assert.Equal(
                key + ":PT0.5S:2026-12-31T23:30:00.5Z",
                key.PerTimeBucket(TimeSpan.FromMilliseconds(500), NewYear.AddMilliseconds(700))
            );
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }
}
