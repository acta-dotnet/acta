using System.Data.Common;

namespace Acta;

/// <summary>The take behind every door of <see cref="ISequences"/> that gives a number out.</summary>
internal sealed class NextSequenceHandler(IDbSession session)
{
    public async Task<NextSequenceResponse> HandleAsync(NextSequenceCommand command, CancellationToken ct)
    {
        var name = SequenceName.Canonicalize(command.Name);
        if (DbStepContext.Running is { } step && (command.Transaction is null || command.Transaction != step.Opened))
        {
            throw new InvalidOperationException(
                $"A number of sequence '{name}' taken inside the database step '{step.Name}', but not on its transaction, would "
                    + "commit apart from the step. Take it with step.NextSequenceAsync, which stores it with the step or not at all."
            );
        }

        var store = new StoreCommand("NextSequence");
        void Bind(DbCommand cmd) => cmd.Add(session.Dialect, ActaSchema.Sequence.SequenceName, name);
        var numbers = command.Transaction is { } transaction
            ? await session.ExecuteInTransactionAsync(transaction, store, Bind, static reader => reader.GetInt64(0), ct)
            : await session.ExecuteAsync(store, Bind, static reader => reader.GetInt64(0), ct);
        return numbers.Count > 0
            ? new NextSequenceResponse(numbers[0])
            : throw new InvalidOperationException($"Sequence '{name}' has given out its last number, {long.MaxValue}.");
    }
}
