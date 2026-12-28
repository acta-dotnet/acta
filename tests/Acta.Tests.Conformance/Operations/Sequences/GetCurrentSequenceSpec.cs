using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acta.Tests.Conformance.Operations.Sequences;

/// <summary>
/// Conformance for <c>GetCurrentSequence</c>, the read behind <see cref="ISequences.GetCurrentAsync"/>: it answers where a
/// sequence stands, or null, and leaves the next take's number alone. A sequence is the ledger's, so every name here is the
/// test's own.
/// </summary>
[ConformanceSpec(
    "get-current-sequence.point-read",
    "A read answers where a sequence stands and takes nothing",
    Area = "Sequences",
    Contract = "GetCurrentSequence answers the last number a sequence gave out or the floor it was stored at, null when it does not exist, and takes no number."
)]
public sealed class GetCurrentSequenceSpec : ActaStorageTestBase<ConformanceFixture>
{
    private SequencesOperations Sequences => Services.GetRequiredService<SequencesOperations>();

    [Fact(DisplayName = "A name that does not exist answers null, and the read does not store it")]
    public async Task A_missing_sequence_answers_null()
    {
        var ct = TestContext.Current.CancellationToken;
        var name = Unique("invoice");

        Assert.Null(await Sequences.GetCurrentAsync(name, ct));

        Assert.False(await IsStoredAsync(name, ct));
    }

    [Fact(DisplayName = "After three takes a read answers 3, and the next take answers 4")]
    public async Task A_read_answers_the_last_number_and_takes_none()
    {
        var ct = TestContext.Current.CancellationToken;
        var name = Unique("invoice");
        for (var taken = 1; taken <= 3; taken++)
        {
            Assert.Equal(taken, await Sequences.NextAsync(name, ct));
        }

        Assert.Equal(3, await Sequences.GetCurrentAsync(name, ct));
        Assert.Equal(3, await Sequences.GetCurrentAsync(name, ct));

        Assert.Equal(4, await Sequences.NextAsync(name, ct));
    }

    [Theory(DisplayName = "After a floor on a new name a read answers the floor, zero included")]
    [InlineData(104283)]
    [InlineData(0)]
    public async Task A_read_answers_a_floor(long floor)
    {
        var ct = TestContext.Current.CancellationToken;
        var name = Unique("invoice");
        await Sequences.EnsureAsync(name, floor, ct);

        Assert.Equal(floor, await Sequences.GetCurrentAsync(name, ct));
    }

    [Fact(DisplayName = "Letter case and surrounding spaces in the name read the same sequence")]
    public async Task A_name_is_read_as_it_is_stored()
    {
        var ct = TestContext.Current.CancellationToken;
        var name = Unique("invoice");
        await Sequences.EnsureAsync(name, 7, ct);

        Assert.Equal(7, await Sequences.GetCurrentAsync($" {name.ToUpperInvariant()} ", ct));
    }

    [Theory(DisplayName = "A name a take would refuse is refused by the read, and nothing is stored")]
    [InlineData("")]
    [InlineData("invoice/2026")]
    [InlineData("SYS.invoice")]
    [InlineData(" LOCKS_FENCE_SEQ ")]
    [InlineData("a234567890123456789012345678901234567890123456789012345678901234x")]
    public async Task A_refused_name_stores_nothing(string name)
    {
        var ct = TestContext.Current.CancellationToken;

        await Assert.ThrowsAnyAsync<ArgumentException>(() => Sequences.GetCurrentAsync(name, ct));

        // Looked for as spelled: the lowercase of Acta's own name is its row, which exists on some databases.
        Assert.False(await IsStoredAsync(name.Trim(), ct));
    }

    private async Task<bool> IsStoredAsync(string name, CancellationToken ct) =>
        await Db.From<SequenceEntity>().Where(s => s.SequenceName == name).SingleOrDefaultAsync(ct) is not null;
}
