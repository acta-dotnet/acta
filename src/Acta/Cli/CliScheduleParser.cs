using System.Globalization;

namespace Acta;

/// <summary>
/// Parses <c>jobs schedule &lt;list|get|upsert|remove|trigger|preview&gt;</c> invocations into a <see cref="CliCommand"/>.
/// </summary>
internal static class CliScheduleParser
{
    internal static bool TryParse(IReadOnlyList<string> args, out CliCommand command, out string? error)
    {
        command = new CliCommand(CliVerb.Help, null, null, null, null, null, Json: false);
        error = null;

        if (args.Count < 2)
        {
            error = "Verb 'schedule' requires a subcommand: list, get, upsert, remove, trigger, or preview.";
            return false;
        }

        var sub = args[1];
        var verb = sub switch
        {
            "list" => CliVerb.ScheduleList,
            "get" => CliVerb.ScheduleGet,
            "upsert" => CliVerb.ScheduleUpsert,
            "remove" => CliVerb.ScheduleRemove,
            "trigger" => CliVerb.ScheduleTrigger,
            "preview" => CliVerb.SchedulePreview,
            _ => (CliVerb?)null,
        };
        if (verb is null)
        {
            error = $"Unknown schedule subcommand '{sub}'. Expected: list, get, upsert, remove, trigger, or preview.";
            return false;
        }

        string? target = null;
        string? ns = null;
        string? jobName = null;
        ScheduleOrigin? origin = null;
        string? tenant = null;
        var all = false;
        int? take = null;
        string? cursor = null;
        string? expression = null;
        string? calendar = null;
        string? tz = null;
        var misfire = MisfireStrategy.CatchUpOnce;
        var maxOutstanding = 1;
        var full = ScheduleFullBehavior.Wait;
        TimeSpan? expireAfter = null;
        ScheduleExpireAction? expireAction = null;
        string? availability = null;
        DateTimeOffset? startAtUtc = null;
        DateTimeOffset? endBeforeUtc = null;
        DateTimeOffset? fromUtc = null;
        var count = 10;
        string? inputJson = null;
        string? description = null;
        string? reason = null;
        string? actor = null;
        var json = false;

        for (var i = 2; i < args.Count; i++)
        {
            var token = args[i];
            switch (token)
            {
                case "--json":
                    json = true;
                    break;
                case "--all":
                    if (verb != CliVerb.ScheduleList)
                    {
                        error = "Flag '--all' is only valid for 'jobs schedule list'.";
                        return false;
                    }
                    all = true;
                    break;
                case "--ns"
                or "--job"
                or "--origin"
                or "--tenant"
                or "--take"
                or "--after"
                or "--expression"
                or "--calendar"
                or "--tz"
                or "--misfire"
                or "--max-outstanding"
                or "--full"
                or "--expire-after"
                or "--expire-action"
                or "--availability"
                or "--start"
                or "--end"
                or "--from"
                or "--count"
                or "--input"
                or "--description"
                or "--reason"
                or "--actor" when i + 1 >= args.Count:
                    error = $"Flag '{token}' requires a value.";
                    return false;
                case "--ns":
                    if (verb != CliVerb.ScheduleList)
                    {
                        error = "Flag '--ns' is only valid for 'jobs schedule list'.";
                        return false;
                    }
                    ns = args[++i];
                    break;
                case "--job":
                    if (verb != CliVerb.ScheduleList)
                    {
                        error = "Flag '--job' is only valid for 'jobs schedule list'.";
                        return false;
                    }
                    jobName = args[++i];
                    break;
                case "--origin":
                    if (verb != CliVerb.ScheduleList)
                    {
                        error = "Flag '--origin' is only valid for 'jobs schedule list'.";
                        return false;
                    }
                    if (!TryParseCode(args[++i], ScheduleOriginExtensions.FromCode, out var parsedOrigin))
                    {
                        error = "Flag '--origin' requires 'declared' or 'dynamic'.";
                        return false;
                    }
                    origin = parsedOrigin;
                    break;
                case "--take":
                    if (verb != CliVerb.ScheduleList)
                    {
                        error = "Flag '--take' is only valid for 'jobs schedule list'.";
                        return false;
                    }
                    if (!int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedTake) || parsedTake <= 0)
                    {
                        error = "Flag '--take' requires a positive integer.";
                        return false;
                    }
                    take = parsedTake;
                    break;
                case "--after":
                    if (verb != CliVerb.ScheduleList)
                    {
                        error = "Flag '--after' is only valid for 'jobs schedule list'.";
                        return false;
                    }
                    cursor = args[++i];
                    break;
                case "--tenant":
                    if (verb is not (CliVerb.ScheduleList or CliVerb.ScheduleUpsert))
                    {
                        error = "Flag '--tenant' is only valid for 'jobs schedule list' and 'jobs schedule upsert'.";
                        return false;
                    }
                    tenant = args[++i];
                    break;
                case "--expression":
                    if (!RequireUpsert(verb, token, out error))
                    {
                        return false;
                    }
                    expression = args[++i];
                    break;
                case "--calendar":
                    if (!RequireUpsert(verb, token, out error))
                    {
                        return false;
                    }
                    calendar = args[++i];
                    break;
                case "--tz":
                    if (!RequireUpsert(verb, token, out error))
                    {
                        return false;
                    }
                    tz = args[++i];
                    break;
                case "--misfire":
                    if (!RequireUpsert(verb, token, out error))
                    {
                        return false;
                    }
                    if (!TryParseCode(args[++i], MisfireStrategyExtensions.FromCode, out var parsedMisfire))
                    {
                        error = "Flag '--misfire' requires skip, catch-up-once, catch-up-latest, or catch-up-all.";
                        return false;
                    }
                    misfire = parsedMisfire;
                    break;
                case "--max-outstanding":
                    if (!RequireUpsert(verb, token, out error))
                    {
                        return false;
                    }
                    if (!int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedMax) || parsedMax < 1)
                    {
                        error = "Flag '--max-outstanding' requires an integer >= 1.";
                        return false;
                    }
                    maxOutstanding = parsedMax;
                    break;
                case "--full":
                    if (!RequireUpsert(verb, token, out error))
                    {
                        return false;
                    }
                    if (!TryParseCode(args[++i], ScheduleFullBehaviorExtensions.FromCode, out var parsedFull))
                    {
                        error = "Flag '--full' requires 'wait' or 'skip'.";
                        return false;
                    }
                    full = parsedFull;
                    break;
                case "--expire-after":
                    if (!RequireUpsert(verb, token, out error))
                    {
                        return false;
                    }
                    if (!TryParseExpireAfter(args[++i], out var parsedExpire))
                    {
                        error = "Flag '--expire-after' requires a positive whole-second duration (e.g. '10m', 'PT10M', or '600').";
                        return false;
                    }
                    expireAfter = parsedExpire;
                    break;
                case "--expire-action":
                    if (!RequireUpsert(verb, token, out error))
                    {
                        return false;
                    }
                    if (!TryParseCode(args[++i], ScheduleExpireActionExtensions.FromCode, out var parsedAction))
                    {
                        error = "Flag '--expire-action' requires 'continue' or 'pause'.";
                        return false;
                    }
                    expireAction = parsedAction;
                    break;
                case "--availability":
                    if (!RequireUpsert(verb, token, out error))
                    {
                        return false;
                    }
                    availability = args[++i];
                    break;
                case "--start":
                    if (!RequireUpsert(verb, token, out error))
                    {
                        return false;
                    }
                    if (!TryParseUtcInstant(args[++i], out var parsedStart))
                    {
                        error = "Flag '--start' requires an ISO-8601 UTC timestamp (e.g. '2027-01-01T00:00:00Z').";
                        return false;
                    }
                    startAtUtc = parsedStart;
                    break;
                case "--end":
                    if (!RequireUpsert(verb, token, out error))
                    {
                        return false;
                    }
                    if (!TryParseUtcInstant(args[++i], out var parsedEnd))
                    {
                        error = "Flag '--end' requires an ISO-8601 UTC timestamp (e.g. '2028-01-01T00:00:00Z').";
                        return false;
                    }
                    endBeforeUtc = parsedEnd;
                    break;
                case "--from":
                    if (verb != CliVerb.SchedulePreview)
                    {
                        error = "Flag '--from' is only valid for 'jobs schedule preview'.";
                        return false;
                    }
                    if (!TryParseUtcInstant(args[++i], out var parsedFrom))
                    {
                        error = "Flag '--from' requires an ISO-8601 UTC timestamp (e.g. '2027-01-01T00:00:00Z').";
                        return false;
                    }
                    fromUtc = parsedFrom;
                    break;
                case "--count":
                    if (verb != CliVerb.SchedulePreview)
                    {
                        error = "Flag '--count' is only valid for 'jobs schedule preview'.";
                        return false;
                    }
                    if (
                        !int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedCount)
                        || parsedCount < 1
                    )
                    {
                        error = "Flag '--count' requires a positive integer.";
                        return false;
                    }
                    count = parsedCount;
                    break;
                case "--input":
                    if (!RequireUpsert(verb, token, out error))
                    {
                        return false;
                    }
                    inputJson = args[++i];
                    break;
                case "--description":
                    if (!RequireUpsert(verb, token, out error))
                    {
                        return false;
                    }
                    description = args[++i];
                    break;
                case "--reason":
                    if (verb is not (CliVerb.ScheduleUpsert or CliVerb.ScheduleRemove or CliVerb.ScheduleTrigger))
                    {
                        error = $"Flag '--reason' is not valid for 'jobs schedule {sub}'.";
                        return false;
                    }
                    reason = args[++i];
                    break;
                case "--actor":
                    if (verb is not (CliVerb.ScheduleUpsert or CliVerb.ScheduleRemove or CliVerb.ScheduleTrigger))
                    {
                        error = $"Flag '--actor' is not valid for 'jobs schedule {sub}'.";
                        return false;
                    }
                    actor = args[++i];
                    if (string.IsNullOrWhiteSpace(actor))
                    {
                        error = "Flag '--actor' requires a name.";
                        return false;
                    }
                    break;
                default:
                    if (token.StartsWith("--", StringComparison.Ordinal))
                    {
                        error = $"Unknown flag '{token}'.";
                        return false;
                    }
                    if (verb == CliVerb.ScheduleList)
                    {
                        error = $"Unexpected argument '{token}'. 'jobs schedule list' takes flags only.";
                        return false;
                    }
                    if (target is null)
                    {
                        target = token;
                    }
                    else
                    {
                        error = $"Unexpected argument '{token}'.";
                        return false;
                    }
                    break;
            }
        }

        if (verb != CliVerb.ScheduleList)
        {
            if (target is null)
            {
                error = $"'jobs schedule {sub}' requires a schedule path '<ns>/<job>/<name>'.";
                return false;
            }
            if (!TrySplitSchedulePath(target, out _, out _, out _))
            {
                error = $"'{target}' is not a valid schedule path. Expected '<namespace>/<job>/<schedule>'.";
                return false;
            }
        }

        if (verb == CliVerb.ScheduleUpsert && (expression is null) == (calendar is null))
        {
            error = "'jobs schedule upsert' requires exactly one of '--expression' or '--calendar'.";
            return false;
        }

        var schedule = new CliScheduleOptions(
            Expression: expression,
            Calendar: calendar,
            TimeZoneId: tz,
            MisfireStrategy: misfire,
            MaxOutstanding: maxOutstanding,
            FullBehavior: full,
            ExpireAfter: expireAfter,
            ExpireAction: expireAction,
            Availability: availability,
            StartAtUtc: startAtUtc,
            EndBeforeUtc: endBeforeUtc,
            TenantName: tenant,
            InputJson: inputJson,
            Description: description,
            JobName: jobName,
            Origin: origin,
            All: all,
            FromUtc: fromUtc,
            Count: count
        );

        command = new CliCommand(
            verb.Value,
            target,
            SignalName: null,
            SignalValue: null,
            Reason: reason,
            Namespace: ns,
            Json: json,
            Take: take,
            Cursor: cursor,
            Actor: actor,
            Schedule: schedule
        );
        return true;
    }

    internal static bool TrySplitSchedulePath(string path, out string jobNamespace, out string jobName, out string scheduleName)
    {
        var parts = path.Split('/');
        if (
            parts.Length == 3
            && !string.IsNullOrWhiteSpace(parts[0])
            && !string.IsNullOrWhiteSpace(parts[1])
            && !string.IsNullOrWhiteSpace(parts[2])
        )
        {
            jobNamespace = parts[0];
            jobName = parts[1];
            scheduleName = parts[2];
            return true;
        }

        jobNamespace = "";
        jobName = "";
        scheduleName = "";
        return false;
    }

    private static bool RequireUpsert(CliVerb? verb, string flag, out string? error)
    {
        if (verb != CliVerb.ScheduleUpsert)
        {
            error = $"Flag '{flag}' is only valid for 'jobs schedule upsert'.";
            return false;
        }

        error = null;
        return true;
    }

    private static bool TryParseCode<TEnum>(string raw, Func<string, TEnum> fromCode, out TEnum value)
        where TEnum : struct, Enum
    {
        try
        {
            var parsed = fromCode(raw.Trim().ToLowerInvariant());
            if (EqualityComparer<TEnum>.Default.Equals(parsed, default))
            {
                value = default;
                return false;
            }

            value = parsed;
            return true;
        }
        catch (ArgumentOutOfRangeException)
        {
            value = default;
            return false;
        }
    }

    private static bool TryParseExpireAfter(string raw, out TimeSpan span)
    {
        var trimmed = raw.Trim();
        if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds) && seconds > 0)
        {
            span = TimeSpan.FromSeconds(seconds);
            return true;
        }

        try
        {
            span = NextOccurrenceCalculator.ParseInterval(trimmed);
            return span > TimeSpan.Zero && span.Ticks % TimeSpan.TicksPerSecond == 0;
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or OverflowException)
        {
            span = default;
            return false;
        }
    }

    // ISO-8601 and nothing else: a date, or a date and a time with an optional Z or offset, read as UTC when it names
    // no zone. A general parse reads 11.12.2026 as 12 November and starts the schedule a month early.
    private static readonly string[] InstantFormats = ["yyyy-MM-dd", "yyyy-MM-dd'T'HH:mmK", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK"];

    private static bool TryParseUtcInstant(string raw, out DateTimeOffset instant) =>
        DateTimeOffset.TryParseExact(
            raw.Trim(),
            InstantFormats,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out instant
        );
}
