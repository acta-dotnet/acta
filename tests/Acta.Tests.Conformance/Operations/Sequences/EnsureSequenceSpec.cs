using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acta.Tests.Conformance.Operations.Sequences;

/// <summary>
/// Conformance for <c>EnsureSequence</c>, the floor behind <see cref="ISequences.EnsureAsync"/>: it stores a sequence that
/// does not exist, raises one that stands lower and never lowers one, also beside takes that race it or that an open
/// transaction still holds. A sequence is the ledger's, so every name here is the test's own.
/// </summary>
[ConformanceSpec(
    "ensure-sequence.floor",
    "A floor stores a sequence or raises it, and never lowers it",
    Area = "Sequences",
    Contract = "EnsureSequence stores a missing sequence at the floor, raises one below it, leaves one at or above it alone, and answers where the sequence stands."
)]
public sealed class EnsureSequenceSpec : ActaStorageTestBase<ConformanceFixture>
{
    /// <summary>A piece of the floor's own text in every dialect, by which a waiting session is found.</summary>
    private const string FloorSql = "sequence_name";

    private SequencesOperations Sequences => Services.GetRequiredService<SequencesOperations>();

    [Fact(DisplayName = "A floor on a new name stores the sequence there, and the next take answers one more")]
    public async Task A_floor_starts_a_new_sequence()
    {
        var ct = TestContext.Current.CancellationToken;
        var name = Unique("invoice");

        Assert.Equal(104283, await Sequences.EnsureAsync(name, 104283, ct));

        Assert.Equal(104284, await Sequences.NextAsync($" {name.ToUpperInvariant()} ", ct));
        Assert.Equal(104284, await LastValueAsync(name, ct));
    }

    [Fact(DisplayName = "A floor above a sequence raises it, and one at or below it changes nothing and answers where it stands")]
    public async Task A_floor_raises_a_sequence_and_never_lowers_it()
    {
        var ct = TestContext.Current.CancellationToken;
        var name = Unique("invoice");
        for (var taken = 1; taken <= 3; taken++)
        {
            Assert.Equal(taken, await Sequences.NextAsync(name, ct));
        }

        Assert.Equal(3, await Sequences.EnsureAsync(name, 2, ct));
        Assert.Equal(3, await Sequences.EnsureAsync(name, 3, ct));
        Assert.Equal(4, await Sequences.NextAsync(name, ct));

        Assert.Equal(10, await Sequences.EnsureAsync(name, 10, ct));
        Assert.Equal(10, await Sequences.EnsureAsync(name, 10, ct));
        Assert.Equal(11, await Sequences.NextAsync(name, ct));
    }

    [Fact(DisplayName = "A floor of zero stores a sequence that has given nothing out, and its first take answers 1")]
    public async Task A_floor_of_zero_gives_nothing_out()
    {
        var ct = TestContext.Current.CancellationToken;
        var name = Unique("invoice");

        Assert.Equal(0, await Sequences.EnsureAsync(name, 0, ct));

        Assert.Equal(1, await Sequences.NextAsync(name, ct));
    }

    [Fact(DisplayName = "A floor takes the largest number, on a new name and on one that stands lower, and the next take is refused")]
    public async Task A_floor_reaches_the_largest_number()
    {
        var ct = TestContext.Current.CancellationToken;
        var (fresh, running) = (Unique("invoice"), Unique("invoice"));
        Assert.Equal(1, await Sequences.NextAsync(running, ct));

        Assert.Equal(long.MaxValue, await Sequences.EnsureAsync(fresh, long.MaxValue, ct));
        Assert.Equal(long.MaxValue, await Sequences.EnsureAsync(running, long.MaxValue, ct));
        Assert.Equal(long.MaxValue, await Sequences.EnsureAsync(running, long.MaxValue - 1, ct));

        await Assert.ThrowsAsync<InvalidOperationException>(() => Sequences.NextAsync(fresh, ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Sequences.NextAsync(running, ct));
        Assert.Equal(long.MaxValue, await LastValueAsync(running, ct));
    }

    [Theory(DisplayName = "A floor waits for the open transaction that took the same name, and stands on what that one left")]
    [InlineData(true, 3)]
    [InlineData(false, 2)]
    public async Task A_floor_waits_for_an_open_take(bool commit, long expected)
    {
        Assert.SkipWhen(
            Db.Provider == DbProvider.Sqlite,
            "SQLite runs one writer, so the floor cannot begin while a take's transaction is open."
        );
        var ct = TestContext.Current.CancellationToken;
        var name = Unique("invoice");
        await using var connection = await Db.OpenConnectionAsync(ct);
        await using var first = await connection.BeginTransactionAsync(ct);
        for (var taken = 1; taken <= 3; taken++)
        {
            Assert.Equal(taken, await Sequences.NextAsync(first, name, ct));
        }

        var floor = Sequences.EnsureAsync(name, 2, ct);
        var wait = Db.Provider == DbProvider.SqlServer ? LockWait.ApplicationLock : LockWait.Row;
        await LockWaitProbe.WaitAsync(Db, FloorSql, wait, floor, first, ct);
        await (commit ? first.CommitAsync(ct) : first.RollbackAsync(ct));

        Assert.Equal(expected, await floor.WaitAsync(SpecWaits.Gate, ct));
        Assert.Equal(expected + 1, await Sequences.NextAsync(name, ct));
    }

    [Fact(DisplayName = "Floors and takes of one new name that race give no number twice, and the sequence ends above every floor")]
    public async Task Racing_floors_and_takes_give_no_number_twice()
    {
        var ct = TestContext.Current.CancellationToken;
        var name = Unique("invoice");
        long[] floors = [40, 10, 30, 20];
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var raises = floors
            .Select(async floor =>
            {
                await start.Task;
                return await Sequences.EnsureAsync(name, floor, ct);
            })
            .ToArray();
        var takes = Enumerable
            .Range(0, 8)
            .Select(async _ =>
            {
                await start.Task;
                return await Sequences.NextAsync(name, ct);
            })
            .ToArray();
        start.SetResult();

        var numbers = await Task.WhenAll(takes).WaitAsync(SpecWaits.Gate, ct);
        var stood = await Task.WhenAll(raises).WaitAsync(SpecWaits.Gate, ct);

        Assert.Equal(numbers.Length, numbers.Distinct().Count());
        Assert.All(stood.Zip(floors), raised =>
            Assert.True(raised.First >= raised.Second, $"a floor of {raised.Second} answered {raised.First}")
        );
        var last = Math.Max(numbers.Max(), floors.Max());
        Assert.True(await Sequences.NextAsync(name, ct) > last, $"the take after the race answered no more than {last}");
    }

    [Theory(DisplayName = "A floor for a name a take would refuse, and a floor below zero, are refused before anything is stored")]
    [InlineData("", 5)]
    [InlineData("invoice/2026", 5)]
    [InlineData("SYS.invoice", 5)]
    [InlineData(" LOCKS_FENCE_SEQ ", 5)]
    [InlineData("a234567890123456789012345678901234567890123456789012345678901234x", 5)]
    [InlineData("below-zero", -1)]
    public async Task A_refused_floor_stores_nothing(string name, long floor)
    {
        var ct = TestContext.Current.CancellationToken;
        // A name the rule takes is the test's own, so that only the floor is what is refused.
        name = floor < 0 ? Unique(name) : name;

        await Assert.ThrowsAnyAsync<ArgumentException>(() => Sequences.EnsureAsync(name, floor, ct));

        // Looked for as spelled: the lowercase of Acta's own name is its row, which a lock acquire moves on some databases.
        Assert.Null(await LastValueAsync(name.Trim(), ct));
    }

    private async Task<long?> LastValueAsync(string name, CancellationToken ct) =>
        (await Db.From<SequenceEntity>().Where(s => s.SequenceName == name).SingleOrDefaultAsync(ct))?.LastValue;
}
