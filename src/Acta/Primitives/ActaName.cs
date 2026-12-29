using System.Buffers;
using System.Collections.Frozen;

namespace Acta;

/// <summary>
/// Makes a name from a business identifier, for what takes a name and not a key: a lane, a tenant, a tag, a schedule, a
/// sequence. <c>Printer/A</c> gives <c>printer-a</c>: a dot or a line break starts a segment, a letter of the Latin
/// script gives its ASCII spelling in lowercase, and each run of anything else is discarded for one <c>-</c>. Two texts
/// can give one name, as <c>Printer A</c> and <c>Printer/A</c> do, and they then share that lane, tenant or counter.
/// </summary>
public static class ActaName
{
    /// <summary>
    /// The name of one segment or more, joined by dots: <c>From("shop", 7, "Hall 2")</c> gives <c>shop.7.hall-2</c>. A
    /// segment is a text, a whole number, a <see cref="Guid"/>, a date or an instant, and a null one is left out. Each is
    /// converted by itself, and a legal one stays as it is but for its case. Never throws: a segment with nothing a name
    /// can hold is left out, <c>default</c> stands for a name with none left, and one longer than 128 characters is cut. A
    /// name under <c>sys.</c> is Acta's own, and what takes the name refuses it.
    /// </summary>
    public static string From(ActaSegment first, params ReadOnlySpan<ActaSegment> more)
    {
        // A name is cut at its length, so it is written in place, and what would stand past the cut is never made.
        Span<char> name = stackalloc char[NameSyntax.ExtendedMaxLength + LongestWrite];
        var length = Append(name, 0, first.Text);
        foreach (var segment in more)
        {
            length = Append(name, length, segment.Text);
        }

        length = Math.Min(length, NameSyntax.ExtendedMaxLength);
        while (length > 0 && name[length - 1] is '.' or '-' or '_')
        {
            length--;
        }

        return length > 0 ? new string(name[..length]) : "default";
    }

    /// <summary>
    /// A name for ids that <see cref="From"/> would not keep apart, such as <c>Printer A</c> and <c>Printer/A</c> or names
    /// in another script: the lowercase hex of the SHA-256 of all the segments' UTF-8 text, joined by colons and otherwise
    /// exactly as given, white space and case included. It is 64 characters, which a sequence takes too, and it can be a
    /// segment of a longer name: <c>ActaName.From("printer", ActaName.Hashed(code))</c>. A null or blank segment is refused,
    /// since every missing id would share one name.
    /// </summary>
    public static string Hashed(ActaSegment first, params ActaSegment[] more) => ActaSegment.Hash(first, more);

    /// <summary>
    /// The lowercase hex of the SHA-256 of <paramref name="content"/>, such as a file's bytes, as a name. Empty content is
    /// refused.
    /// </summary>
    public static string Hashed(ReadOnlySpan<byte> content) => ActaSegment.Hash(content);

    /// <summary>
    /// <see cref="Hashed(ReadOnlySpan{byte})"/> for content too large to hold in memory: reads <paramref name="content"/> from
    /// its position to its end and answers the name the same bytes give. The stream stays the caller's to close.
    /// </summary>
    public static Task<string> HashedAsync(Stream content, CancellationToken ct = default) => ActaSegment.HashAsync(content, ct);

    /// <summary>
    /// Whether a lane, a tenant, a tag, a schedule or a sequence takes <paramref name="text"/> as it is, in any letter case.
    /// The names <c>sys</c> and <c>sys.*</c> are Acta's own, so they are not valid. A sequence takes 64 characters: pass that
    /// as <paramref name="maxLength"/>. It also keeps one name for itself, <c>locks_fence_seq</c>, which is valid here. A
    /// letter is one of A to Z: the check reads no table of the runtime's, as <see cref="From"/> reads none.
    /// </summary>
    public static bool IsValid(string? text, int maxLength = NameSyntax.ExtendedMaxLength)
    {
        var name = NameSyntax.Trim(text);
        var reserved = NameSyntax.StartsWithSystemName(name) && (name.Length == 3 || name[3] == '.');
        if (name.IsEmpty || name.Length > Math.Min(maxLength, NameSyntax.ExtendedMaxLength) || reserved)
        {
            return false;
        }

        while (true)
        {
            var dot = name.IndexOf('.');
            if (!IsSegment(dot < 0 ? name : name[..dot]))
            {
                return false;
            }

            if (dot < 0)
            {
                return true;
            }

            name = name[(dot + 1)..];
        }
    }

    // The rules here and the lists below decide names that are stored for good: a released conversion never changes. So
    // it reads no table of the runtime's, which differs between runtimes and between globalization modes.
    private static int Append(Span<char> name, int length, ReadOnlySpan<char> text)
    {
        while (!text.IsEmpty && length < NameSyntax.ExtendedMaxLength)
        {
            var end = text.IndexOfAny(s_segmentBreaks);
            // White space, - and _ go from both ends of a piece, in whatever order they stand there.
            var piece = NameSyntax.Trim(end < 0 ? text : text[..end], dashes: true);
            text = end < 0 ? default : text[(end + 1)..];

            // A piece that is a segment already stays as it is but for its case. In any other, a run of what a name
            // cannot hold waits as one separator for the next letter, so none is written at a piece's end.
            var asItIs = IsSegment(piece);
            var written = false;
            var separator = '\0';
            foreach (var given in piece)
            {
                if (length >= NameSyntax.ExtendedMaxLength)
                {
                    return length;
                }

                var c = Folded(given);
                string? latin = null;
                if (!asItIs && !char.IsAsciiLetterOrDigit(c) && !s_latin.TryGetValue(c, out latin))
                {
                    // A combining mark goes without a trace: the letter before it stands, as in the one-character spelling.
                    if (written && separator == '\0' && c is not (>= '\u0300' and <= '\u036F'))
                    {
                        separator = c == '_' ? '_' : '-';
                    }

                    continue;
                }

                if (!written && length > 0)
                {
                    name[length++] = '.';
                }

                written = true;
                if (separator != '\0')
                {
                    name[length++] = separator;
                    separator = '\0';
                }

                if (latin is null)
                {
                    name[length++] = c;
                }
                else
                {
                    latin.CopyTo(name[length..]);
                    length += latin.Length;
                }
            }
        }

        return length;
    }

    // What one character can write: a dot, a separator and the three letters of a ligature.
    private const int LongestWrite = 5;

    // A to Z in lowercase, and a full-width letter or digit as the ASCII one 0xFEE0 below it. No other letter is
    // lowercased, and the letters below come in both cases: NLS leaves the capital sharp s and the Kelvin and Angstrom
    // signs as they are, where ICU lowercases them.
    private static char Folded(char c)
    {
        if (c is >= '\uFF10' and <= '\uFF5A' && char.IsAsciiLetterOrDigit((char)(c - 0xFEE0)))
        {
            c = (char)(c - 0xFEE0);
        }

        return c is >= 'A' and <= 'Z' ? (char)(c | 0x20) : c;
    }

    // What a lane takes as it is, in either case of A to Z.
    private static bool IsSegment(ReadOnlySpan<char> piece) =>
        piece.Length > 0
        && char.IsAsciiLetterOrDigit(piece[0])
        && char.IsAsciiLetterOrDigit(piece[^1])
        && !piece.ContainsAnyExcept(s_segmentCharacters);

    private static readonly SearchValues<char> s_segmentCharacters = SearchValues.Create(
        "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-_"
    );

    // A dot and every line break that string.ReplaceLineEndings knows.
    private static readonly SearchValues<char> s_segmentBreaks = SearchValues.Create(".\r\n\f\u0085\u2028\u2029");

    // The letters of the Latin script that Unicode's Latin-ASCII table (CLDR) spells in ASCII, in lowercase and each with
    // its other case, and the letters of living alphabets that table leaves out: the schwa gives a, the open o gives o,
    // the gamma gh, the turned e gives e, the upsilon u and the raised w gives w. Listed rather than decomposed:
    // string.Normalize changes nothing in a process with invariant globalization. \u212A is the Kelvin sign and \u212B the
    // Angstrom sign, which read as K and as the A with a ring.
    private static readonly FrozenDictionary<char, string> s_latin = new (string Latin, string Letters)[]
    {
        ("a", "ÀÁÂÃÄÅàáâãäåĀāĂăĄąƏǍǎǞǟǠǡǺǻȀȁȂȃȦȧȺəᴀᶏḀḁẚẠạẢảẤấẦầ"),
        ("a", "ẨẩẪẫẬậẮắẰằẲẳẴẵẶặ\u212Bⱥ"),
        ("aa", "Ꜳꜳ"),
        ("ae", "ÆæǢǣǼǽᴁ"),
        ("ao", "Ꜵꜵ"),
        ("au", "Ꜷꜷ"),
        ("av", "ꜸꜹꜺꜻ"),
        ("ay", "Ꜽꜽ"),
        ("b", "ƀƁƂƃɃɓʙᴃᵬᶀḂḃḄḅḆḇ"),
        ("c", "ÇçĆćĈĉĊċČčƇƈȻȼɕᴄḈḉꞒꞓ"),
        ("d", "ÐðĎďĐđƉƊƋƌȡɖɗᴅᴆᵭᶁᶑḊḋḌḍḎḏḐḑḒḓꝱꝹꝺ"),
        ("db", "ȸ"),
        ("dz", "ǄǅǆǱǲǳʣʥ"),
        ("e", "ÈÉÊËèéêëĒēĔĕĖėĘęĚěƎƐǝȄȅȆȇȨȩɆɇɛᴇᶒᶓḔḕḖḗḘḙḚḛḜḝẸẹẺẻẼ"),
        ("e", "ẽẾếỀềỂểỄễỆệⱸ"),
        ("f", "ƑƒᵮᶂḞḟꜰꝻꝼ"),
        ("ff", "ﬀ"),
        ("ffi", "ﬃ"),
        ("ffl", "ﬄ"),
        ("fi", "ﬁ"),
        ("fl", "ﬂ"),
        ("g", "ĜĝĞğĠġĢģƓǤǥǦǧǴǵɠɡɢʛᶃḠḡꞠꞡꞬ"),
        ("gh", "Ɣɣ"),
        ("h", "ĤĥĦħȞȟɦɧʜḢḣḤḥḦḧḨḩḪḫẖⱧⱨꞪ"),
        ("hv", "ƕǶ"),
        ("i", "ÌÍÎÏìíîïĨĩĪīĬĭĮįİıƖƗǏǐȈȉȊȋɨɩɪᵻᶖḬḭḮḯỈỉỊịꞮ"),
        ("ij", "Ĳĳ"),
        ("j", "ĴĵǰȷɈɉɟʝᴊꞲ"),
        ("k", "ĶķƘƙǨǩᴋᶄḰḱḲḳḴḵ\u212AⱩⱪꝀꝁꝂꝃꝄꝅꞢꞣ"),
        ("l", "ĹĺĻļĽľĿŀŁłƚȴȽɫɬɭʟᴌᶅḶḷḸḹḺḻḼḽⱠⱡⱢꝆꝇꝈꝉꝲꞭ"),
        ("lj", "Ǉǈǉ"),
        ("ll", "Ỻỻ"),
        ("ls", "ʪ"),
        ("lz", "ʫ"),
        ("m", "ɱᴍᵯᶆḾḿṀṁṂṃⱮꝳ"),
        ("n", "ÑñŃńŅņŇňŉŊŋƝƞǸǹȠȵɲɳɴᵰᶇṄṅṆṇṈṉṊṋꝴꞐꞑꞤꞥ"),
        ("nj", "Ǌǋǌ"),
        ("o", "ÒÓÔÕÖØòóôõöøŌōŎŏŐőƆƠơǑǒǪǫǬǭǾǿȌȍȎȏȪȫȬȭȮȯȰȱɔᴏṌṍṎṏṐ"),
        ("o", "ṑṒṓỌọỎỏỐốỒồỔổỖỗỘộỚớỜờỞởỠỡỢợⱺꝊꝋꝌꝍ"),
        ("oe", "Œœɶ"),
        ("oi", "Ƣƣ"),
        ("oo", "Ꝏꝏ"),
        ("p", "ƤƥᴘᵱᵽᶈṔṕṖṗⱣꝐꝑꝒꝓꝔꝕ"),
        ("q", "ĸʠꝖꝗꝘꝙ"),
        ("qp", "ȹ"),
        ("r", "ŔŕŖŗŘřƦȐȑȒȓɌɍɼɽɾʀᵲᵳᶉṘṙṚṛṜṝṞṟⱤꝵꝶꞦꞧ"),
        ("s", "ŚśŜŝŞşŠšſȘșȿʂᵴᶊṠṡṢṣṤṥṦṧṨṩẛẜẝⱾꜱꞨꞩꟅ"),
        ("ss", "ßẞ"),
        ("st", "ﬅﬆ"),
        ("t", "ŢţŤťŦŧƫƬƭƮȚțȶȾʈᴛᵵṪṫṬṭṮṯṰṱẗⱦꝷꞆꞇ"),
        ("th", "ÞþᵺꝤꝥꝦꝧ"),
        ("ts", "ʦ"),
        ("u", "ÙÚÛÜùúûüŨũŪūŬŭŮůŰűŲųƯưƱǓǔǕǖǗǘǙǚǛǜȔȕȖȗɄʉʊᴜᵾᶙṲṳṴṵṶ"),
        ("u", "ṷṸṹṺṻỤụỦủỨứỪừỬửỮữỰự"),
        ("ue", "ᵫ"),
        ("v", "ƲʋᴠᶌṼṽṾṿỼỽⱱⱴꝞꝟ"),
        ("vy", "Ꝡꝡ"),
        ("w", "ŴŵʷᴡẀẁẂẃẄẅẆẇẈẉẘⱲⱳ"),
        ("x", "ᶍẊẋẌẍ"),
        ("y", "ÝýÿŶŷŸƳƴȲȳɎɏʏẎẏẙỲỳỴỵỶỷỸỹỾỿ"),
        ("z", "ŹźŻżŽžƵƶȤȥɀʐʑᴢᵶᶎẐẑẒẓẔẕⱫⱬⱿꟆ"),
    }
        .SelectMany(static group => group.Letters.Select(letter => KeyValuePair.Create(letter, group.Latin)))
        .ToFrozenDictionary();
}

/// <summary><see cref="ActaName"/> as an extension of the text it converts.</summary>
public static class ActaNameExtensions
{
    /// <summary>The name for <paramref name="text"/>, as <see cref="ActaName.From"/> makes it.</summary>
    public static string ToActaName(this string? text) => ActaName.From(text);
}
