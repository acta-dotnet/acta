namespace Acta;

/// <summary><see cref="ISequences.GetCurrentAsync"/>: one point read by name, null when no sequence has it.</summary>
internal sealed class GetCurrentSequenceHandler(IDbSession session)
{
    public Task<GetCurrentSequenceResponse?> HandleAsync(GetCurrentSequenceQuery query, CancellationToken ct)
    {
        if (StepContext.Transactional is { } step)
        {
            throw step.Refuse(
                "A read of a sequence after the step's first database ask runs on another connection, and could wait "
                    + "without end for a number the step has taken. Read it outside the step."
            );
        }
        var name = SequenceName.Canonicalize(query.Name);

        return session.QuerySingleAsync(
            "GetCurrentSequence",
            cmd => cmd.Add(session.Dialect, ActaSchema.Sequence.SequenceName, name),
            static reader => new GetCurrentSequenceResponse(reader.GetInt64(0)),
            ct
        );
    }
}
