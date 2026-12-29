namespace Acta;

/// <summary>
/// Hand-rolled parser for the jobs CLI: verb, positional target (and signal name), then flags.
/// Grammar: jobs verb [target] [name] [--reason msg] [--value json] [--actor name] [--ns ns] [--json]. A missing
/// target parses as null and the runner rejects it with a usage error.
/// </summary>
internal static class CliCommandParser
{
    /// <summary>The reserved first process argument that switches the host into CLI mode.</summary>
    public const string ReservedWord = "jobs";

    /// <summary>
    /// Inspects the full command line (index 0 is the executable path). Returns the args after the reserved word when it
    /// is the first argument after any host switches, null otherwise. A switch is read as the configuration provider
    /// reads one with no switch mappings, as a default host does: <c>--key value</c>, <c>/key value</c>, <c>--key=value</c>,
    /// <c>key=value</c>, or a lone <c>-x</c> it ignores. So <c>--environment Staging jobs migrate</c> runs the verb instead
    /// of booting workers.
    /// </summary>
    public static string[]? DetectInvocation(string[] commandLineArgs)
    {
        for (var i = 1; i < commandLineArgs.Length; i++)
        {
            var arg = commandLineArgs[i];
            if (string.Equals(arg, ReservedWord, StringComparison.Ordinal))
            {
                return commandLineArgs[(i + 1)..];
            }

            if (arg.StartsWith("--", StringComparison.Ordinal) || arg.StartsWith('/'))
            {
                if (!arg.Contains('=', StringComparison.Ordinal))
                {
                    i++;
                }
            }
            else if (!arg.StartsWith('-') && !arg.Contains('=', StringComparison.Ordinal))
            {
                return null;
            }
        }

        return null;
    }

    /// <summary>
    /// Parses the args after the reserved word into a CliCommand. Returns false with a usage
    /// message in <paramref name="error"/> on any malformed input; command is then Help.
    /// </summary>
    public static bool TryParse(IReadOnlyList<string> args, out CliCommand command, out string? error)
    {
        command = new CliCommand(CliVerb.Help, null, null, null, null, null, Json: false);
        error = null;

        // help ignores any trailing tokens; everything after it is irrelevant to usage output.
        if (args.Count == 0 || string.Equals(args[0], "help", StringComparison.Ordinal))
        {
            return true;
        }

        if (string.Equals(args[0], "schedule", StringComparison.Ordinal))
        {
            return CliScheduleParser.TryParse(args, out command, out error);
        }

        if (string.Equals(args[0], "sequence", StringComparison.Ordinal))
        {
            return CliSequenceParser.TryParse(args, out command, out error);
        }

        var verb = args[0] switch
        {
            "info" => CliVerb.Info,
            "status" => CliVerb.Status,
            "input" => CliVerb.Input,
            "result" => CliVerb.Result,
            "cancel" => CliVerb.Cancel,
            "pause" => CliVerb.Pause,
            "resume" => CliVerb.Resume,
            "restart" => CliVerb.Restart,
            "signal" => CliVerb.Signal,
            "clear-signal" => CliVerb.ClearSignal,
            "debug" => CliVerb.Debug,
            "events" => CliVerb.Events,
            "explain" => CliVerb.Explain,
            "enqueue" => CliVerb.Enqueue,
            "migrate" => CliVerb.Migrate,
            "deploy" => CliVerb.Deploy,
            _ => (CliVerb?)null,
        };
        if (verb is null)
        {
            error = $"Unknown verb '{args[0]}'. Run 'jobs help' for usage.";
            return false;
        }

        string? target = null;
        string? signalName = null;
        string? signalValue = null;
        string? reason = null;
        string? actor = null;
        string? ns = null;
        int? take = null;
        string? cursor = null;
        string? inputJson = null;
        string? key = null;
        string? tenant = null;
        var json = false;
        var brk = false;
        var force = false;
        var dryRun = false;

        for (var i = 1; i < args.Count; i++)
        {
            var token = args[i];
            switch (token)
            {
                case "--json":
                    json = true;
                    break;
                case "--break":
                    brk = true;
                    break;
                case "--force":
                    force = true;
                    break;
                case "--dry-run":
                    dryRun = true;
                    break;
                case "--reason"
                or "--ns"
                or "--value"
                or "--take"
                or "--after"
                or "--actor"
                or "--input"
                or "--key"
                or "--tenant" when i + 1 >= args.Count:
                    error = $"Flag '{token}' requires a value.";
                    return false;
                // An empty variable in a script would otherwise make the next flag the key, one key for every job.
                case "--key" when args[i + 1].StartsWith("--", StringComparison.Ordinal):
                    error = "Flag '--key' requires a value.";
                    return false;
                case "--reason":
                    reason = args[++i];
                    break;
                case "--ns":
                    ns = args[++i];
                    break;
                case "--value":
                    signalValue = args[++i];
                    break;
                case "--after":
                    cursor = args[++i];
                    break;
                case "--input":
                    inputJson = args[++i];
                    break;
                case "--key":
                    key = args[++i];
                    break;
                case "--tenant":
                    tenant = args[++i];
                    break;
                case "--take":
                    if (!int.TryParse(args[++i], out var parsed) || parsed <= 0)
                    {
                        error = "Flag '--take' requires a positive integer.";
                        return false;
                    }
                    take = parsed;
                    break;
                case "--actor":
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
                    if (target is null)
                    {
                        target = token;
                    }
                    else if (verb is CliVerb.Signal or CliVerb.ClearSignal && signalName is null)
                    {
                        signalName = token;
                    }
                    else
                    {
                        error = $"Unexpected argument '{token}'.";
                        return false;
                    }
                    break;
            }
        }

        if (verb is CliVerb.Signal or CliVerb.ClearSignal && signalName is null)
        {
            error = $"Verb '{args[0]}' requires a job and a signal name.";
            return false;
        }
        if (reason is not null && verb is not (CliVerb.Cancel or CliVerb.Pause or CliVerb.Resume or CliVerb.Restart))
        {
            error = $"Flag '--reason' is not valid for verb '{args[0]}'.";
            return false;
        }
        if (
            actor is not null
            && verb
                is not (
                    CliVerb.Cancel
                    or CliVerb.Pause
                    or CliVerb.Resume
                    or CliVerb.Restart
                    or CliVerb.Signal
                    or CliVerb.ClearSignal
                    or CliVerb.Debug
                )
        )
        {
            error = $"Flag '--actor' is not valid for verb '{args[0]}'.";
            return false;
        }
        if (signalValue is not null && verb != CliVerb.Signal)
        {
            error = $"Flag '--value' is only valid for verb 'signal'.";
            return false;
        }
        if ((take is not null || cursor is not null) && verb != CliVerb.Events)
        {
            error = $"Flags '--take'/'--after' are only valid for verb 'events'.";
            return false;
        }
        if ((inputJson ?? key ?? tenant) is not null && verb != CliVerb.Enqueue)
        {
            error = "Flags '--input', '--key' and '--tenant' are only valid for verb 'enqueue'.";
            return false;
        }
        if (verb == CliVerb.Enqueue && (target is null || key is null))
        {
            error = "Verb 'enqueue' requires a job '<ns>/<job>' and '--key', so that a repeated command enqueues nothing twice.";
            return false;
        }
        if (verb == CliVerb.Enqueue && ns is not null)
        {
            error = "Verb 'enqueue' takes no '--ns': the job's path names its namespace.";
            return false;
        }
        if (brk && verb != CliVerb.Debug)
        {
            error = $"Flag '--break' is only valid for verb 'debug'.";
            return false;
        }
        if (force && verb is not (CliVerb.Deploy or CliVerb.Migrate))
        {
            error = "Flag '--force' is only valid for verbs 'deploy' and 'migrate'.";
            return false;
        }
        if (dryRun && verb != CliVerb.Deploy)
        {
            error =
                "Flag '--dry-run' is only valid for verb 'deploy': migrate applies the schema first, and a dry run cannot roll that back.";
            return false;
        }
        if (verb is CliVerb.Migrate or CliVerb.Deploy && (target is not null || ns is not null))
        {
            error = $"Verb '{args[0]}' takes no job and no '--ns': it acts on the database and namespaces this host is configured with.";
            return false;
        }

        command = new CliCommand(
            verb.Value,
            target,
            signalName,
            signalValue,
            reason,
            ns,
            json,
            take,
            cursor,
            brk,
            force,
            actor,
            dryRun,
            InputJson: inputJson,
            IdempotencyKey: key,
            TenantName: tenant
        );
        return true;
    }
}
