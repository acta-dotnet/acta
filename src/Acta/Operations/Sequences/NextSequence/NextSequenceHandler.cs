using System.Data.Common;

namespace Acta;

/// <summary>The take behind every door of <see cref="ISequences"/> that gives a number out.</summary>
internal sealed class NextSequenceHandler(IDbSession session)
{
    public async Task<NextSequenceResponse> HandleAsync(NextSequenceCommand command, CancellationToken ct)
    {
        RequireStepTransaction(command.Transaction);
        var name = SequenceName.Canonicalize(command.Name);

        var store = new StoreCommand("NextSequence");
        void Bind(DbCommand cmd) => cmd.Add(session.Dialect, ActaSchema.Sequence.SequenceName, name);
        var numbers = command.Transaction is { } transaction
            ? await session.ExecuteInTransactionAsync(transaction, store, Bind, static reader => reader.GetInt64(0), ct)
            : await session.ExecuteAsync(store, Bind, static reader => reader.GetInt64(0), ct);
        return numbers.Count > 0
            ? new NextSequenceResponse(numbers[0])
            : throw new InvalidOperationException($"Sequence '{name}' has given out its last number, {long.MaxValue}.");
    }

    internal static StepContext? RequireStepTransaction(DbTransaction? transaction)
    {
        var step = StepContext.Transactional;
        if (step is not null && (transaction is null || transaction != step.Opened))
        {
            throw step.Refuse(
                "A number taken off the step's transaction would commit apart from the step. Take it with step.NextSequenceAsync."
            );
        }
        return step;
    }
}
