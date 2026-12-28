namespace Acta;

/// <summary>
/// The floor behind <see cref="ISequences.EnsureAsync"/>: one statement that stores a sequence or raises it and never lowers
/// it, so the call is safe to repeat.
/// </summary>
internal sealed class EnsureSequenceHandler(IDbSession session)
{
    public async Task<EnsureSequenceResponse> HandleAsync(EnsureSequenceCommand command, CancellationToken ct)
    {
        var name = SequenceName.Canonicalize(command.Name);
        ArgumentOutOfRangeException.ThrowIfNegative(command.AtLeast, "atLeast");
        if (DbStepContext.Running is { } step)
        {
            throw new InvalidOperationException(
                $"A floor for sequence '{name}' set inside the database step '{step.Name}' would commit apart from the step, and "
                    + "would wait without end for a number the step has taken. Set it where the application starts."
            );
        }

        var numbers = await session.ExecuteAsync(
            new StoreCommand("EnsureSequence"),
            cmd =>
            {
                cmd.Add(session.Dialect, ActaSchema.Sequence.SequenceName, name);
                cmd.Add(session.Dialect, ActaSchema.Sequence.LastValue, command.AtLeast);
            },
            static reader => reader.GetInt64(0),
            ct
        );
        return new EnsureSequenceResponse(numbers[0]);
    }
}
