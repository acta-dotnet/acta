using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml;

namespace Acta;

/// <summary>
/// A key, built as a URI is built: segments in order, a colon between them. Each call answers a new key with one more
/// segment, as in <c>ActaKey.From("invoice", customer.Id).PerMonth()</c>, and the key becomes a <see cref="string"/> by
/// itself wherever a key is asked for: an idempotency key, a concurrency key or an alert's deduplication key. Two keys
/// are equal when their texts are, and JSON stores a key as its text. How a value is written never changes, since keys
/// are stored with jobs; which day an instant is in a time zone is read from the host's data for that zone. It
/// replaces <see cref="IdempotencyKey"/>, which 1.2 deletes.
/// </summary>
[JsonConverter(typeof(ActaKeyJsonConverter))]
public readonly record struct ActaKey
{
    /// <summary>The most characters a key holds, counted as <see cref="string.Length"/> counts them.</summary>
    public const int MaxLength = NameSyntax.ExtendedMaxLength;

    private readonly string? _text;

    /// <summary>
    /// A key by the idempotency key's rule, the strictest a key has, so its text fits every parameter that takes a key.
    /// An alert alone keeps one prefix more for its own, <c>auto:</c>, and refuses a deduplication key under it.
    /// </summary>
    internal ActaKey(string text, string paramName) => _text = KeySyntax.CanonicalizeIdempotencyKey(text, paramName);

    // A default key would otherwise become a null text, and its job would be stored without a key.
    private string Text => _text ?? throw new InvalidOperationException("This key is empty: begin one with ActaKey.From.");

    /// <summary>
    /// A key of one segment or more: <c>ActaKey.From("process-order", 1042)</c> gives <c>process-order:1042</c>. A segment
    /// is trimmed and otherwise stays as given, its case and a colon in it included, so <c>"a:b", "c"</c> and
    /// <c>"a", "b:c"</c> are one key. A null or blank segment is refused, since the jobs that then shared a key would be
    /// one job, and so is a key over <see cref="MaxLength"/> characters or one that starts with <c>sys.</c>.
    /// </summary>
    public static ActaKey From(ActaSegment first, params ActaSegment[] more)
    {
        // An array and no span: a literal null would arrive as an empty span, and the missing segment would go unnoticed.
        ArgumentNullException.ThrowIfNull(more);

        // A key that is taken fits its length, so it is joined in place, and a longer one is only counted, to be refused
        // with the length it would have.
        Span<char> key = stackalloc char[MaxLength];
        var text = KeySyntax.Canonicalize(first.Text!, nameof(first));
        long length = text.Length;
        text.CopyTo(key);
        foreach (var segment in more)
        {
            text = KeySyntax.Canonicalize(segment.Text!, nameof(more));
            if (length + 1 + text.Length <= key.Length)
            {
                key[(int)length] = ':';
                text.CopyTo(key[((int)length + 1)..]);
            }

            length += 1 + text.Length;
        }

        return length <= key.Length
            ? new ActaKey(new string(key[..(int)length]), nameof(first))
            : throw new ArgumentException(KeySyntax.TooLong(length, MaxLength), nameof(first));
    }

    /// <summary>
    /// Reads a text from outside, such as a request's header, as a key without throwing: true with the key
    /// <c>From(text)</c> gives, and false where <c>From</c> would refuse the text, a null included.
    /// </summary>
    public static bool TryParse([NotNullWhen(true)] string? text, out ActaKey key)
    {
        var taken = KeySyntax.TryCanonicalizeIdempotencyKey(text, out var canonical);
        key = taken ? new ActaKey(canonical, nameof(text)) : default;
        return taken;
    }

    /// <summary>
    /// One key for each day in <paramref name="timeZoneId"/>, <c>"UTC"</c> or an IANA id such as <c>"Europe/Ljubljana"</c>.
    /// The day is the one of <paramref name="at"/>, or today when it is null. The zone chooses the day, by the host's
    /// time-zone data, and is not in the key; <see cref="PerDay(DateOnly)"/> reads no zone. A <see cref="DateTime"/>
    /// passed as the instant converts by its kind, and one without a kind counts as the host's local time.
    /// </summary>
    public ActaKey PerDay(string timeZoneId = "UTC", DateTimeOffset? at = null) => PerDay(LocalDate(timeZoneId, at));

    /// <summary>One key for <paramref name="day"/>, written as <c>yyyy-MM-dd</c>.</summary>
    public ActaKey PerDay(DateOnly day) => Add(day.ToString("O", CultureInfo.InvariantCulture), nameof(day));

    /// <summary>
    /// One key for each ISO 8601 week, as <see cref="PerDay(string, DateTimeOffset?)"/> takes its day, written as
    /// <c>2026-W53</c>: a week starts on Monday, and the first days of January can belong to the year before.
    /// </summary>
    public ActaKey PerWeek(string timeZoneId = "UTC", DateTimeOffset? at = null) => PerWeek(LocalDate(timeZoneId, at));

    /// <summary>One key for the ISO 8601 week of <paramref name="day"/>.</summary>
    public ActaKey PerWeek(DateOnly day)
    {
        var date = day.ToDateTime(TimeOnly.MinValue);
        return Add(
            string.Create(CultureInfo.InvariantCulture, $"{ISOWeek.GetYear(date):0000}-W{ISOWeek.GetWeekOfYear(date):00}"),
            nameof(day)
        );
    }

    /// <summary>
    /// One key for each month, as <see cref="PerDay(string, DateTimeOffset?)"/> takes its day, written as <c>2026-12</c>.
    /// </summary>
    public ActaKey PerMonth(string timeZoneId = "UTC", DateTimeOffset? at = null) => PerMonth(LocalDate(timeZoneId, at));

    /// <summary>One key for the month of <paramref name="day"/>.</summary>
    public ActaKey PerMonth(DateOnly day) => Add(day.ToString("yyyy-MM", CultureInfo.InvariantCulture), nameof(day));

    /// <summary>
    /// One key for each hour in UTC, of <paramref name="at"/> or of now when it is null, written as <c>2026-12-31T23Z</c>.
    /// A <see cref="DateTime"/> without a kind counts as the host's local time, here and in <see cref="PerTimeBucket"/>.
    /// </summary>
    public ActaKey PerHour(DateTimeOffset? at = null) =>
        Add((at ?? DateTimeOffset.UtcNow).UtcDateTime.ToString("yyyy-MM-dd'T'HH'Z'", CultureInfo.InvariantCulture), nameof(at));

    /// <summary>
    /// One key for each period of a fixed <paramref name="size"/> that holds <paramref name="at"/>, or now when it is null. The
    /// periods follow one another from the start of 1970 in UTC, each holding its start and not its end, and the key holds
    /// the size, as a schedule's interval is written, and the period's start: <c>PT15M:2026-12-31T23:30:00Z</c>. A period
    /// of an hour or a day is another key than <see cref="PerHour"/> or <see cref="PerDay(DateOnly)"/> writes.
    /// </summary>
    public ActaKey PerTimeBucket(TimeSpan size, DateTimeOffset? at = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(size, TimeSpan.Zero);
        var instant = (at ?? DateTimeOffset.UtcNow).UtcTicks;
        var elapsed = (instant - DateTimeOffset.UnixEpoch.UtcTicks) % size.Ticks;
        var start = instant - (elapsed < 0 ? elapsed + size.Ticks : elapsed);
        if (start < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(size), size, "The period that holds the instant begins before the year 1.");
        }

        ActaSegment written = new DateTimeOffset(start, TimeSpan.Zero);
        return Add($"{XmlConvert.ToString(size)}:{written.Text}", nameof(size));
    }

    /// <summary>
    /// Adds the hash of an id that is too long for a key, such as a URL: the lowercase hex of the SHA-256 of the segments'
    /// UTF-8 text, joined by colons and otherwise exactly as given, white space and case included. What stands before it
    /// stays readable and has at most 63 characters. A null or blank segment is refused.
    /// </summary>
    public ActaKey Hashed(ActaSegment first, params ActaSegment[] more) => Add(ActaSegment.Hash(first, more), nameof(first));

    /// <summary>
    /// Adds the lowercase hex of the SHA-256 of <paramref name="content"/>, such as a file's bytes, so the same content is
    /// one job whatever its file is called. Empty content is refused.
    /// </summary>
    public ActaKey Hashed(ReadOnlySpan<byte> content) => Add(ActaSegment.Hash(content), nameof(content));

    /// <summary>
    /// <see cref="Hashed(ReadOnlySpan{byte})"/> for content too large to hold in memory: reads <paramref name="content"/> from
    /// its position to its end and adds the hash the same bytes give. The stream stays the caller's to close.
    /// </summary>
    public async Task<ActaKey> HashedAsync(Stream content, CancellationToken ct = default) =>
        Add(await ActaSegment.HashAsync(content, ct), nameof(content));

    /// <summary>The key's text.</summary>
    public override string ToString() => Text;

    public static implicit operator string(ActaKey key) => key.Text;

    /// <summary>The key as a segment of another: <c>ActaKey.From(order, "payment")</c>.</summary>
    public static implicit operator ActaSegment(ActaKey key) => key.Text;

    private ActaKey Add(string segment, string paramName) => new($"{Text}:{segment}", paramName);

    private static DateOnly LocalDate(string timeZoneId, DateTimeOffset? at)
    {
        ArgumentNullException.ThrowIfNull(timeZoneId);
        var id = NameSyntax.Trimmed(timeZoneId);
        return TimeZoneSyntax.IsValidIanaOrUtc(id) && TimeZoneInfo.TryFindSystemTimeZoneById(id, out var zone)
            ? ZonedTime.LocalDate((at ?? DateTimeOffset.UtcNow).UtcDateTime, zone)
            : throw new ArgumentException(
                $"'{timeZoneId}' is no time zone this host knows. Use \"UTC\" or an IANA zone id such as \"Europe/Ljubljana\".",
                nameof(timeZoneId)
            );
    }
}

/// <summary>Stores an <see cref="ActaKey"/> as its text, and reads one back by the rule a key is built to.</summary>
public sealed class ActaKeyJsonConverter : JsonConverter<ActaKey>
{
    public override ActaKey Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        try
        {
            return new ActaKey(reader.GetString()!, nameof(reader));
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            throw new JsonException("Invalid key.", ex);
        }
    }

    public override void Write(Utf8JsonWriter writer, ActaKey value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteStringValue(value.ToString());
    }
}
