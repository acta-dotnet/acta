using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Acta.Tests.Conformance.Testing;
using Xunit;

namespace Acta.Tests.Abstractions;

/// <summary>
/// The names <see cref="ActaName"/> makes. They are stored with jobs, so a row here that has shipped never changes: another
/// answer for the same text would split a lane, a tenant or a counter in two.
/// </summary>
public sealed class ActaNameTests
{
    // The SHA-256 the guide gives a port to check itself by. Names are stored, so it is never updated.
    private const string EveryCharacter = "483fcc5cac00b0eaa358433a08516b179eb6ac80fbaacda264a77540fcaeee14";

    [Theory]
    [InlineData("printer-a", "printer-a")]
    [InlineData("Printer-A", "printer-a")]
    [InlineData(" shop.printer_2 ", "shop.printer_2")]
    [InlineData("a--b", "a--b")]
    [InlineData("5F0C2D1E-7B1A-4C55-9E0B-0A1B2C3D4E5F", "5f0c2d1e-7b1a-4c55-9e0b-0a1b2c3d4e5f")]
    [InlineData("Printer/A", "printer-a")]
    [InlineData("Printer A", "printer-a")]
    [InlineData("Printer -- / A", "printer-a")]
    [InlineData("ana@shop.example", "ana-shop.example")]
    [InlineData("O'Neil & Sons", "o-neil-sons")]
    [InlineData("Črpalka 3", "crpalka-3")]
    [InlineData("ČRPALKA 3", "crpalka-3")]
    [InlineData("C\u030Crpalka 3", "crpalka-3")]
    [InlineData("Straße 12", "strasse-12")]
    [InlineData("STRAẞE 12", "strasse-12")]
    [InlineData("300 \u212A", "300-k")]
    [InlineData("5 \u212Bngstr\u00F6m", "5-angstrom")]
    [InlineData("Đuro & Ørsted", "duro-orsted")]
    [InlineData("İzmir 1", "izmir-1")]
    // The ij ligature, the open o, the schwa, five letters of Latin Extended-A, four hooked letters and the ffi ligature.
    [InlineData("R\u0133n", "rijn")]
    [InlineData("K\u0254fi", "kofi")]
    [InlineData("M\u0259mm\u0259dov", "mammadov")]
    [InlineData("\u014B \u017F \u0138 \u0140 \u0149", "n-s-q-l-n")]
    [InlineData("\u0253\u0257\u0199\u01B4", "bdky")]
    [InlineData("O\uFB03ce 3", "office-3")]
    // The gamma, the turned e, the upsilon and the raised w, which living alphabets write with.
    [InlineData("Tamazi\u0263t", "tamazight")]
    [InlineData("k\u01DDl\u01DD b\u028Al ag\u02B7mar", "kele-bul-agwmar")]
    // A click letter and the glottal stop: no ASCII letter stands for them.
    [InlineData("\u01C3Kung ba\u0294a", "kung-ba-a")]
    // Full-width P12, a--b and a.b_c: a letter or a digit gives the ASCII one, and the punctuation is what a name cannot hold.
    [InlineData("\uFF30\uFF11\uFF12", "p12")]
    [InlineData("\uFF41--\uFF42", "a-b")]
    [InlineData("\uFF41\uFF0E\uFF42\uFF3F\uFF43", "a-b-c")]
    [InlineData("a--b.Printer/A", "a--b.printer-a")]
    [InlineData("_a-_b-.Printer/A", "a-_b.printer-a")]
    [InlineData("a--b/c", "a-b-c")]
    [InlineData("a..b", "a.b")]
    [InlineData(".a._-.b.", "a.b")]
    [InlineData("-printer_", "printer")]
    // White space, - and _ go from the ends in whatever order they stand there, and what is left is a segment already.
    [InlineData("- a--b -", "a--b")]
    [InlineData(" -a--b- ", "a--b")]
    [InlineData("-_ a__b _-", "a__b")]
    [InlineData("a--b!", "a-b")]
    [InlineData("!a--b", "a-b")]
    [InlineData("a_ -b", "a_b")]
    [InlineData("a -_b", "a-b")]
    [InlineData("printer _2", "printer-2")]
    [InlineData("printer_ 2", "printer_2")]
    [InlineData("tab\there", "tab-here")]
    [InlineData("Printer \U0001F5A8\uFE0F 2", "printer-2")]
    [InlineData("Æble ǽ ø\u0301 ǿ", "aeble-ae-o-o")]
    [InlineData("printer.sys.orders", "printer.sys.orders")]
    [InlineData("Hall \u03A9 3", "hall-3")]
    [InlineData("Привет.Hall 3", "hall-3")]
    [InlineData("12 m²", "12-m")]
    [InlineData("\uD83D printer", "printer")]
    [InlineData("a\u0378b", "a-b")]
    [InlineData("Hall 2.Printer/A", "hall-2.printer-a")]
    [InlineData("ACME d.o.o.", "acme-d.o.o")]
    [InlineData("192.168.1.20", "192.168.1.20")]
    [InlineData("Hall 2\nPrinter A", "hall-2.printer-a")]
    [InlineData("Hall 2\r\nPrinter A", "hall-2.printer-a")]
    [InlineData("Hall 2\r\n  \r\n\t-Printer A_", "hall-2.printer-a")]
    [InlineData("\n\nPrinter A\r\n\r\n", "printer-a")]
    [InlineData("Shop\n\n.\n\nPrinter A", "shop.printer-a")]
    [InlineData("a\fb\u0085c\u2028d\u2029e", "a.b.c.d.e")]
    [InlineData(
        """

            Shop Nova.Gorica

            Hall 2

            Printer/A

            """,
        "shop-nova.gorica.hall-2.printer-a"
    )]
    public void A_text_gives_its_name(string text, string name)
    {
        Assert.Equal(name, ActaName.From(text));
        Assert.Equal(name, text.ToActaName());
        Assert.True(ActaName.IsValid(name));
        Assert.True(ActaName.IsValid($" {name.ToUpperInvariant()} "));
        Assert.Equal(name, ActaName.From(name));
    }

    [Theory]
    [InlineData("printer", "Hall 2/A", "printer.hall-2-a")]
    [InlineData("printer", "Printer-A", "printer.printer-a")]
    [InlineData("shop", "Hall 2\n\nPrinter A\n", "shop.hall-2.printer-a")]
    [InlineData("shop", "a--b.Printer/A", "shop.a--b.printer-a")]
    [InlineData("shop", "///", "shop")]
    [InlineData("", "Hall 2", "hall-2")]
    [InlineData("Shop 1", "sys.orders", "shop-1.sys.orders")]
    public void A_leading_part_is_joined_by_a_dot(string prefix, string text, string name) =>
        Assert.Equal(name, ActaName.From(prefix, text));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("\r\n\n")]
    [InlineData("///")]
    [InlineData("._-")]
    [InlineData("Привет")]
    public void A_text_with_nothing_a_name_can_hold_gives_default(string? text)
    {
        Assert.Equal("default", ActaName.From(text));
        Assert.Equal("default", ActaName.From(text, text, default));
        Assert.Equal("printer.7", ActaName.From("printer", text, 7));
        Assert.False(ActaName.IsValid(text));
    }

    // A name of Acta's own is given back as it is: what takes the name refuses it, and says why.
    [Theory]
    [InlineData("SYS", "sys")]
    [InlineData("sys.orders", "sys.orders")]
    [InlineData("sys\nOrders", "sys.orders")]
    public void A_name_of_Actas_own_stays_and_is_not_valid(string text, string name)
    {
        Assert.Equal(name, ActaName.From(text));
        Assert.False(ActaName.IsValid(name));
        Assert.True(ActaName.IsValid(ActaName.From("shop", text)));
    }

    /// <summary>What the guide's "Two identifiers can give one name" lists: a sign, another script and a text past the cut.</summary>
    [Fact]
    public void Two_identifiers_can_give_one_name()
    {
        Assert.Equal(ActaName.From(5), ActaName.From(-5));
        Assert.Equal("1", ActaName.From("Склад 1"));
        Assert.Equal("1", ActaName.From("Офис 1"));
        Assert.Equal("shop", ActaName.From("shop", "Москва"));
        Assert.Equal("shop", ActaName.From("shop", "Казань"));
        Assert.Equal("shop.5", ActaName.From("shop", "Москва", 5));
        Assert.Equal(ActaName.From(new string('x', 128) + "a"), ActaName.From(new string('x', 128) + "b"));
    }

    /// <summary>
    /// The check reads no table of the runtime's either. One runtime's lowercasing makes a k of the Kelvin sign and
    /// another's leaves it, so it is no letter of a name, and <see cref="ActaName.From"/> makes the k of it.
    /// </summary>
    [Fact]
    public void A_name_is_valid_by_one_rule_on_every_runtime()
    {
        Assert.True(ActaName.IsValid("\u00A0Printer-A\u3000"));
        Assert.True(ActaName.IsValid("sysx"));
        Assert.True(ActaName.IsValid("a.sys"));
        Assert.False(ActaName.IsValid("\u212A--a"));
        Assert.Equal("k-a", ActaName.From("\u212A--A"));
        Assert.False(ActaName.IsValid("a\u200Bb"));
        Assert.False(ActaName.IsValid("\u200Ba"));
        Assert.False(ActaName.IsValid("a..b"));
        Assert.False(ActaName.IsValid("a.-b"));
        Assert.False(ActaName.IsValid("a_.b"));
        Assert.False(ActaName.IsValid("Sys"));
        Assert.False(ActaName.IsValid("SYS.x"));
    }

    [Fact]
    public void A_text_a_number_a_guid_a_date_and_a_character_are_parts()
    {
        var id = new Guid("5F0C2D1E-7B1A-4C55-9E0B-0A1B2C3D4E5F");
        const long number = 9007199254740993L;

        Assert.Equal("customer.42", ActaName.From("customer", 42));
        Assert.Equal("customer.0", ActaName.From("customer", 0));
        Assert.Equal("customer.5", ActaName.From("customer", -5));
        Assert.Equal("customer.9007199254740993", ActaName.From("Customer", number));
        Assert.Equal("customer.5f0c2d1e-7b1a-4c55-9e0b-0a1b2c3d4e5f", ActaName.From("customer", id));
        Assert.Equal("customer.5f0c2d1e7b1a4c559e0b0a1b2c3d4e5f", ActaName.From("customer", id.ToString("N")));
        Assert.Equal("hall.a", ActaName.From("hall", 'A'));
        Assert.Equal("invoice.2026-02-09", ActaName.From("invoice", new DateOnly(2026, 2, 9)));
        var eight = new DateTimeOffset(2026, 2, 9, 8, 0, 0, TimeSpan.FromHours(1));
        Assert.Equal("report.2026-02-09t07-00-00z", ActaName.From("report", eight));
        Assert.Equal("bin.1.2.3.4", ActaName.From("bin", (byte)1, (short)2, 3u, 4L));
        Assert.Equal("shop.7.hall-2.printer-a.3", ActaName.From("shop", 7, "Hall 2", "Printer/A", 3));
    }

    [Fact]
    public void A_nullable_part_counts_when_it_has_a_value()
    {
        int? number = 42;
        int? noNumber = null;
        Guid? noId = null;
        DateOnly? noDate = null;

        char? letter = 'A';
        char? noLetter = null;

        Assert.Equal("row.a", ActaName.From("row", letter));
        Assert.Equal("row", ActaName.From("row", noLetter));
        Assert.Equal(ActaName.Hashed("row", 'A'), ActaName.Hashed("row", letter));
        Assert.Equal("customer.42", ActaName.From("customer", number));
        Assert.Equal("customer.7", ActaName.From("customer", noNumber, noId, noDate, 7));
    }

    /// <summary>The hash is the SHA-256 of all the parts as given, which any tool recomputes, and never one <c>From</c> adds.</summary>
    [Fact]
    public void A_hashed_name_keeps_apart_what_a_converted_one_joins()
    {
        Assert.Equal("4799faa8bc208a016f047bfe8e90a3f76c9c25095b077bf3255b04a854f5dac1", ActaName.Hashed("Printer/A"));
        Assert.Equal("87614acd7c74a3ae4e6a8fcdd7cb0049de7269585531812dc5245e91d0472b10", ActaName.Hashed("Printer A"));
        Assert.Equal("dd679c0b9fd408a04148aa7d30c9df393f67b7227f65693fffe0ed6d0f0ade59", ActaName.Hashed("Привет"));
        Assert.Equal("8d93bab675f4c1f0bc7346230d0d3df4bb6ea7326876068a27c651b8038e70d8", ActaName.Hashed(1, 23));
        Assert.Equal(ActaName.Hashed("1:23"), ActaName.Hashed(1, 23));
        Assert.NotEqual(ActaName.Hashed(1, 23), ActaName.Hashed(12, 3));
        Assert.NotEqual(ActaName.Hashed("printer", "A"), ActaName.Hashed("scanner", "A"));
        Assert.NotEqual(ActaName.Hashed("A"), ActaName.Hashed("a"));
        Assert.NotEqual(ActaName.Hashed("A"), ActaName.Hashed(" A"));
        Assert.Equal(ActaName.Hashed("Привет"), ActaName.Hashed("Привет"u8));
    }

    /// <summary>A hash is a name of 64 characters, which a sequence takes, and a segment of a longer one.</summary>
    [Fact]
    public void A_hashed_name_is_a_name_and_a_segment_of_one()
    {
        var hash = ActaName.Hashed("Printer/A");

        Assert.Equal(64, hash.Length);
        Assert.True(ActaName.IsValid(hash, 64));
        Assert.Equal($"printer.{hash}", ActaName.From("printer", hash));
        Assert.Equal(64, ActaName.Hashed(new string('x', 100_000)).Length);
    }

    /// <summary>A hash is asked for to keep ids apart, and every missing id would share one.</summary>
    [Fact]
    public void A_hashed_name_refuses_a_missing_segment()
    {
        string? noText = null;
        int? noNumber = null;
        byte[]? noBytes = null;

        Assert.Throws<ArgumentNullException>(() => ActaName.Hashed(noText));
        Assert.Throws<ArgumentNullException>(() => ActaName.Hashed(noNumber));
        Assert.Throws<ArgumentException>(() => ActaName.Hashed(""));
        Assert.Throws<ArgumentException>(() => ActaName.Hashed(" "));
        Assert.Throws<ArgumentNullException>(() => ActaName.Hashed("printer", noText));
        Assert.Throws<ArgumentNullException>(() => ActaName.Hashed("printer", null!));
        Assert.Throws<ArgumentNullException>(() => ActaName.Hashed("printer", new ActaSegment[1]));
        Assert.ThrowsAny<ArgumentException>(() => ActaName.Hashed("\uD83D"));
        Assert.Throws<ArgumentException>(() => ActaName.Hashed(noBytes));
        Assert.Throws<ArgumentException>(() => ActaName.Hashed(Array.Empty<byte>()));
    }

    [Fact]
    public void A_name_begins_with_any_segment()
    {
        Assert.Equal("42", ActaName.From(42));
        Assert.Equal("7.hall-2", ActaName.From(7, "Hall 2"));
        Assert.Equal("5f0c2d1e-7b1a-4c55-9e0b-0a1b2c3d4e5f.x", ActaName.From(new Guid("5F0C2D1E-7B1A-4C55-9E0B-0A1B2C3D4E5F"), "x"));
    }

    [Fact]
    public void A_name_past_its_length_is_cut()
    {
        Assert.Equal(new string('x', 128), ActaName.From(new string('x', 128)));
        Assert.Equal(new string('x', 128), ActaName.From(new string('x', 200)));
        Assert.Equal("a", ActaName.From("a" + new string('-', 127) + "b"));
        Assert.Equal(new string('x', 127), ActaName.From(new string('x', 127), "b"));
        Assert.Equal(new string('x', 120) + ".abcdefg", ActaName.From(new string('x', 120), "abcdefghij"));
        Assert.Equal(new string('x', 127), ActaName.From(new string('x', 127) + "_a"));
        Assert.False(ActaName.IsValid(new string('x', 65), maxLength: 64));
        Assert.False(ActaName.IsValid(new string('x', 129), maxLength: 200));
    }

    /// <summary>A letter that gives two or three is cut like any other text, and a name never ends in a separator the cut left.</summary>
    [Fact]
    public void A_letter_that_gives_several_is_cut_inside_them()
    {
        static string X(int count) => new('x', count);

        Assert.Equal(X(127) + "s", ActaName.From(X(127) + "ß"));
        Assert.Equal(X(126) + "-s", ActaName.From(X(126) + "/ß"));
        Assert.Equal(X(127), ActaName.From(X(127) + "/ß"));
        Assert.Equal(X(126) + ".s", ActaName.From(X(126), "ß"));
        Assert.Equal(X(126) + "ff", ActaName.From(X(126) + "\uFB03"));
        Assert.Equal(X(125) + "-ff", ActaName.From(X(125) + "/\uFB03"));
        Assert.Equal(X(124) + ".ffi", ActaName.From(X(124), "\uFB03"));
        // A segment that stays as it is keeps its doubled dash at the cut, and one that is converted loses it.
        Assert.Equal("a--" + new string('b', 125), ActaName.From("a--" + new string('b', 130)));
        Assert.Equal("a-" + new string('b', 126), ActaName.From("a--" + new string('b', 130) + "/"));
    }

    [Fact]
    public void A_full_width_letter_or_digit_gives_the_ascii_one()
    {
        for (var c = '\uFF00'; c <= '\uFFEF'; c++)
        {
            var ascii = (char)(c - 0xFEE0);
            var kept = char.IsAsciiLetterOrDigit(ascii) ? char.ToLowerInvariant(ascii).ToString() : "";
            Assert.Equal("x" + kept, ActaName.From("x" + c));
        }
    }

    /// <summary>
    /// A port is written from the guide's "Converting a name outside Acta", so the table there is the one the conversion
    /// has: every character from U+0080 up to the full-width forms that a name keeps, by what it becomes. The Kelvin sign
    /// and the Angstrom sign read as K and as the A with a ring, so the guide names those two in a sentence.
    /// </summary>
    [Fact]
    public void The_guide_lists_the_letters_a_name_keeps()
    {
        var guide = File.ReadAllText(Path.Combine(IntegrationConfig.FindRepoRoot(), "docs", "developer-guide.md")).ReplaceLineEndings("\n");
        var section = guide[guide.IndexOf("### Converting a name outside Acta", StringComparison.Ordinal)..];
        var from = section.IndexOf("```text\n", StringComparison.Ordinal) + "```text\n".Length;
        var table = section[from..section.IndexOf("\n```", from, StringComparison.Ordinal)];

        var kept = new SortedDictionary<string, string>(StringComparer.Ordinal);
        for (var c = '\u0080'; c < '\uFF00'; c++)
        {
            if (c is not ('\u212A' or '\u212B') && ActaName.From("x" + c) is { Length: > 1 } name)
            {
                kept[name[1..]] = kept.GetValueOrDefault(name[1..]) + c;
            }
        }

        Assert.Equal(string.Join("\n", kept.Select(k => $"{k.Key} {k.Value}")), table);
        Assert.Equal("xk", ActaName.From("x\u212A"));
        Assert.Equal("xa", ActaName.From("x\u212B"));
        Assert.Contains($"is `{EveryCharacter}`", section, StringComparison.Ordinal);
    }

    /// <summary>
    /// Every UTF-16 code unit, in the middle of a text, first, last, as a segment of its own and at either end of a name
    /// that stands as it is, gives the name it gave in 1.1.1, on every runtime and in every globalization mode. Names are
    /// stored, so this hash is never updated: a run that fails found a change to the conversion, or a table of the
    /// runtime's that the conversion reads, and that is undone.
    /// </summary>
    [Fact]
    public void Every_character_gives_the_name_it_gave_in_1_1_1()
    {
        var names = new StringBuilder();
        for (var i = 0; i <= char.MaxValue; i++)
        {
            var c = (char)i;
            names.Append(i.ToString("X4", CultureInfo.InvariantCulture)).Append('=');
            names.Append(ActaName.From("a" + c + "b")).Append('|').Append(ActaName.From(c + "ab")).Append('|');
            names.Append(ActaName.From("ab" + c)).Append('|').Append(ActaName.From("a", c.ToString(), "b")).Append('|');
            names.Append(ActaName.From(c + "a--b")).Append('|').Append(ActaName.From("a--b" + c)).Append('\n');
        }

        Assert.Equal(EveryCharacter, Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(names.ToString()))));
    }
}
