using System.Data.Common;

namespace Acta;

/// <summary><see cref="ISequences"/>, one line per operation.</summary>
internal sealed class SequencesOperations(
    NextSequenceHandler nextSequence,
    EnsureSequenceHandler ensureSequence,
    GetCurrentSequenceHandler getCurrentSequence,
    ListSequencesHandler listSequences
) : ISequences
{
    public async Task<long> NextAsync(string name, CancellationToken ct = default) =>
        (await nextSequence.HandleAsync(new NextSequenceCommand(name), ct)).Number;

    public Task<long> NextAsync(DbTransaction transaction, string name, CancellationToken ct = default)
    {
        var step = NextSequenceHandler.RequireStepTransaction(transaction);
        ArgumentNullException.ThrowIfNull(transaction);
        return step is not null
            ? step.SubmitAsync(() => name, (sequence, token) => NextSequenceAsync(transaction, sequence, token), ct)
            : NextSequenceAsync(transaction, name, ct);
    }

    internal async Task<long> NextSequenceAsync(DbTransaction transaction, string name, CancellationToken ct) =>
        (await nextSequence.HandleAsync(new NextSequenceCommand(name, transaction), ct)).Number;

    public async Task<long> EnsureAsync(string name, long atLeast, CancellationToken ct = default) =>
        (await ensureSequence.HandleAsync(new EnsureSequenceCommand(name, atLeast), ct)).LastValue;

    public async Task<long?> GetCurrentAsync(string name, CancellationToken ct = default) =>
        (await getCurrentSequence.HandleAsync(new GetCurrentSequenceQuery(name), ct))?.LastValue;

    public Task<ListSequencesResponse> ListAsync(ListSequencesQuery? query = null, CancellationToken ct = default) =>
        listSequences.HandleAsync(query ?? new ListSequencesQuery(), ct);
}
