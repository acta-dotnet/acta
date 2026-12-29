using System.Globalization;

namespace Acta;

/// <summary>
/// Parses <c>jobs sequence &lt;list|get|ensure&gt;</c> invocations into a <see cref="CliCommand"/>.
/// </summary>
internal static class CliSequenceParser
{
    internal static bool TryParse(IReadOnlyList<string> args, out CliCommand command, out string? error)
    {
        command = new CliCommand(CliVerb.Help, null, null, null, null, null, Json: false);
        error = null;

        if (args.Count < 2)
        {
            error = "Verb 'sequence' requires a subcommand: list, get, or ensure.";
            return false;
        }

        var sub = args[1];
        var verb = sub switch
        {
            "list" => CliVerb.SequenceList,
            "get" => CliVerb.SequenceGet,
            "ensure" => CliVerb.SequenceEnsure,
            _ => (CliVerb?)null,
        };
        if (verb is null)
        {
            error = $"Unknown sequence subcommand '{sub}'. Expected: list, get, or ensure.";
            return false;
        }

        string? target = null;
        string? prefix = null;
        int? take = null;
        string? cursor = null;
        long? atLeast = null;
        var json = false;

        for (var i = 2; i < args.Count; i++)
        {
            var token = args[i];
            switch (token)
            {
                case "--json":
                    json = true;
                    break;
                case "--prefix" or "--take" or "--after" when verb != CliVerb.SequenceList:
                    error = $"Flag '{token}' is only valid for 'jobs sequence list'.";
                    return false;
                case "--at-least" when verb != CliVerb.SequenceEnsure:
                    error = "Flag '--at-least' is only valid for 'jobs sequence ensure'.";
                    return false;
                case "--prefix" or "--take" or "--after" or "--at-least" when i + 1 >= args.Count:
                    error = $"Flag '{token}' requires a value.";
                    return false;
                case "--prefix":
                    prefix = args[++i];
                    break;
                case "--take":
                    if (!int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedTake) || parsedTake <= 0)
                    {
                        error = "Flag '--take' requires a positive integer.";
                        return false;
                    }
                    take = parsedTake;
                    break;
                case "--after":
                    cursor = args[++i];
                    break;
                case "--at-least":
                    if (
                        !long.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedFloor)
                        || parsedFloor < 0
                    )
                    {
                        error = "Flag '--at-least' requires an integer >= 0.";
                        return false;
                    }
                    atLeast = parsedFloor;
                    break;
                default:
                    if (token.StartsWith("--", StringComparison.Ordinal))
                    {
                        error = $"Unknown flag '{token}'.";
                        return false;
                    }
                    if (verb == CliVerb.SequenceList)
                    {
                        error = $"Unexpected argument '{token}'. 'jobs sequence list' takes flags only.";
                        return false;
                    }
                    if (target is not null)
                    {
                        error = $"Unexpected argument '{token}'.";
                        return false;
                    }
                    target = token;
                    break;
            }
        }

        if (verb != CliVerb.SequenceList && target is null)
        {
            error = $"'jobs sequence {sub}' requires a sequence name.";
            return false;
        }

        if (verb == CliVerb.SequenceEnsure && atLeast is null)
        {
            error = "'jobs sequence ensure' requires '--at-least <n>'.";
            return false;
        }

        command = new CliCommand(
            verb.Value,
            target,
            SignalName: null,
            SignalValue: null,
            Reason: null,
            Namespace: null,
            Json: json,
            Take: take,
            Cursor: cursor,
            NamePrefix: prefix,
            AtLeast: atLeast
        );
        return true;
    }
}
