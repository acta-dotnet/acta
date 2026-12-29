namespace Acta;

internal sealed partial class CliCommandRunner
{
    private async Task<int> RunSequenceAsync(CliCommand command, CancellationToken ct)
    {
        switch (command.Verb)
        {
            case CliVerb.SequenceList:
            {
                var page = await jobs.Sequences.ListAsync(new ListSequencesQuery(command.NamePrefix, command.Take, command.Cursor), ct);
                CliOutput.WriteSequenceList(output, page, command.Json);
                return ExitOk;
            }
            case CliVerb.SequenceGet:
            {
                var name = NameSyntax.CanonicalizeDataName(command.Target!, "name");
                if (await jobs.Sequences.GetCurrentAsync(name, ct) is not { } current)
                {
                    await error.WriteLineAsync($"sequence '{name}' not found.");
                    return ExitNotFound;
                }

                CliOutput.WriteSequence(output, name, current, command.Json);
                return ExitOk;
            }
            case CliVerb.SequenceEnsure:
            {
                var name = NameSyntax.CanonicalizeDataName(command.Target!, "name");
                var current = await jobs.Sequences.EnsureAsync(name, command.AtLeast!.Value, ct);
                CliOutput.WriteSequence(output, name, current, command.Json);
                return ExitOk;
            }
            default:
                return ExitUsage;
        }
    }
}
