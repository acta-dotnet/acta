using System.Data.Common;

namespace Acta.Tests.AspNetCore.Fakes;

/// <summary>
/// <see cref="ISequences"/> staged by name: "missing" reads as absent, every other sequence stands at
/// <see cref="Current"/>, and the list is empty. No take is staged.
/// </summary>
internal sealed class FakeSequences : ISequences
{
    public const long Current = 104283;

    public FakeSequences()
    {
        Ensure = static (_, atLeast, _) => Task.FromResult(Math.Max(Current, atLeast));
        GetCurrent = static (name, _) => Task.FromResult<long?>(name == "missing" ? null : Current);
        List = static (_, _) => Task.FromResult(new ListSequencesResponse([], null, false, 50, null));
    }

    public Func<string, long, CancellationToken, Task<long>> Ensure { get; set; }

    public Func<string, CancellationToken, Task<long?>> GetCurrent { get; set; }

    public Func<ListSequencesQuery, CancellationToken, Task<ListSequencesResponse>> List { get; set; }

    Task<long> ISequences.NextAsync(string name, CancellationToken ct) => throw new NotSupportedException();

    /// <summary>The take on a transaction, for a spec that sets it.</summary>
    public Func<DbTransaction, string, CancellationToken, Task<long>>? Next { get; set; }

    Task<long> ISequences.NextAsync(DbTransaction transaction, string name, CancellationToken ct) =>
        Next?.Invoke(transaction, name, ct) ?? throw new NotSupportedException();

    Task<long> ISequences.EnsureAsync(string name, long atLeast, CancellationToken ct) => Ensure(name, atLeast, ct);

    Task<long?> ISequences.GetCurrentAsync(string name, CancellationToken ct) => GetCurrent(name, ct);

    Task<ListSequencesResponse> ISequences.ListAsync(ListSequencesQuery? query, CancellationToken ct) =>
        List(query ?? new ListSequencesQuery(), ct);
}
