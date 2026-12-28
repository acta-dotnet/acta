namespace Acta;

/// <summary><see cref="ISequences.GetCurrentAsync"/>: one point read by name, null when no sequence has it.</summary>
internal sealed class GetCurrentSequenceHandler(IDbSession session)
{
    public Task<GetCurrentSequenceResponse?> HandleAsync(GetCurrentSequenceQuery query, CancellationToken ct)
    {
        var name = SequenceName.Canonicalize(query.Name);
        if (DbStepContext.Running is { } step)
        {
            throw new InvalidOperationException(
                $"A read of sequence '{name}' inside the database step '{step.Name}' runs on another connection, and could wait "
                    + "without end for a number the step has taken. Read it outside the step."
            );
        }

        return session.QuerySingleAsync(
            "GetCurrentSequence",
            cmd => cmd.Add(session.Dialect, ActaSchema.Sequence.SequenceName, name),
            static reader => new GetCurrentSequenceResponse(reader.GetInt64(0)),
            ct
        );
    }
}
