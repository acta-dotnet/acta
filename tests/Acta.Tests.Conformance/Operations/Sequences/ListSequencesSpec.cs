using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acta.Tests.Conformance.Operations.Sequences;

/// <summary>
/// Conformance for <c>ListSequences</c>, the list behind <see cref="ISequences.ListAsync"/>: a keyset page of sequences by
/// name, kept to a prefix read as text, with an opt-in total. A sequence is the ledger's, so each fact lists by a stem of
/// its own.
/// </summary>
[ConformanceSpec(
    "list-sequences.keyset-page",
    "ListSequences pages sequences by name, kept to a prefix, with an opt-in total",
    Area = "Sequences",
    Contract = "ListSequences pages the sequences whose names start with the prefix by name ascending, each once, with an opt-in count, and never lists Acta's own."
)]
public sealed class ListSequencesSpec : ActaStorageTestBase<ConformanceFixture>
{
    private SequencesOperations Sequences => Services.GetRequiredService<SequencesOperations>();

    [Fact(DisplayName = "A list answers the sequences of its prefix by name, each with where it stands, and no other")]
    public async Task A_list_is_ordered_and_kept_to_its_prefix()
    {
        var ct = TestContext.Current.CancellationToken;
        var stem = Unique("invoice");
        await Sequences.EnsureAsync($"{stem}.c", 30, ct);
        await Sequences.EnsureAsync($"{stem}.a", 0, ct);
        await Sequences.NextAsync($"{stem}.b", ct);
        // One holds the stem further in, and one shares only a part of it.
        await Sequences.EnsureAsync($"x.{stem}", 5, ct);
        await Sequences.EnsureAsync(Unique("order"), 5, ct);

        var page = await Sequences.ListAsync(new ListSequencesQuery($" {stem.ToUpperInvariant()} "), ct);

        Assert.Equal(
            [($"{stem}.a", 0L), ($"{stem}.b", 1L), ($"{stem}.c", 30L)],
            page.Items.Select(static item => (item.Name, item.Current))
        );
        Assert.False(page.HasMore);
        Assert.Null(page.NextCursor);
        Assert.Null(page.TotalCount);
    }

    [Fact(DisplayName = "A walk through NextCursor in small pages visits every sequence once, in order, and each page counts them all")]
    public async Task A_walk_visits_every_sequence_once()
    {
        var ct = TestContext.Current.CancellationToken;
        var stem = Unique("invoice");
        string[] names = [$"{stem}.a", $"{stem}.b", $"{stem}.c", $"{stem}.d", $"{stem}.e"];
        foreach (var name in names)
        {
            await Sequences.NextAsync(name, ct);
        }

        var pages = new List<ListSequencesResponse>();
        string? cursor = null;
        do
        {
            var page = await Sequences.ListAsync(new ListSequencesQuery(stem, PageSize: 2, cursor, IncludeTotal: true), ct);
            pages.Add(page);
            cursor = page.NextCursor;
            Assert.Equal(cursor is not null, page.HasMore);
            Assert.True(pages.Count <= names.Length, "the walk did not end");
        } while (cursor is not null);

        Assert.Equal([2, 2, 1], pages.Select(static page => page.Items.Count));
        Assert.Equal(names, pages.SelectMany(static page => page.Items).Select(static item => item.Name));
        Assert.All(pages, page => Assert.Equal(names.Length, page.TotalCount));
    }

    [Theory(DisplayName = "Acta's own counter is neither listed nor counted, with no prefix and with its own name as the prefix")]
    [InlineData(null)]
    [InlineData("locks_fence_seq")]
    public async Task The_fencing_counter_is_not_listed(string? prefix)
    {
        var ct = TestContext.Current.CancellationToken;
        // Next to Acta's own name in the order, so the walk to it passes where that row would stand.
        var name = Unique("locks_fence_seq");
        await Sequences.NextAsync(name, ct);

        var seen = new List<string>();
        string? cursor = null;
        do
        {
            var page = await Sequences.ListAsync(new ListSequencesQuery(prefix, PageSize: 100, cursor), ct);
            seen.AddRange(page.Items.Select(static item => item.Name));
            cursor = page.NextCursor;
        } while (cursor is not null && !seen.Contains(name));

        Assert.Contains(name, seen);
        Assert.DoesNotContain("locks_fence_seq", seen);
    }

    [Fact(DisplayName = "An underscore in the prefix matches only itself")]
    public async Task An_underscore_is_no_wildcard()
    {
        var ct = TestContext.Current.CancellationToken;
        var stem = Unique("invoice");
        await Sequences.NextAsync($"{stem}_a", ct);
        await Sequences.NextAsync($"{stem}-a", ct);
        await Sequences.NextAsync($"{stem}xa", ct);

        var page = await Sequences.ListAsync(new ListSequencesQuery($"{stem}_", IncludeTotal: true), ct);

        Assert.Equal($"{stem}_a", Assert.Single(page.Items).Name);
        Assert.Equal(1, page.TotalCount);
    }

    [Theory(DisplayName = "A prefix no sequence's name can start with is refused, a percent sign included")]
    [InlineData("%")]
    [InlineData("invoice%")]
    [InlineData("invoice/")]
    [InlineData("[a-z]")]
    [InlineData("a234567890123456789012345678901234567890123456789012345678901234x")]
    public async Task An_impossible_prefix_is_refused(string prefix)
    {
        var ct = TestContext.Current.CancellationToken;

        await Assert.ThrowsAsync<ArgumentException>(() => Sequences.ListAsync(new ListSequencesQuery(prefix), ct));
    }
}
