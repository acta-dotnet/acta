using Xunit;

namespace Acta.Tests.Context;

/// <summary>
/// The names that tie a parent to its children are a stored protocol, so each is pinned byte for byte from fixed refs and
/// keys, against hashes computed outside the code: a change to one would leave every stored tree under names nothing reads.
/// </summary>
public sealed class ChildNameProtocolTests
{
    // In ordinal order of the hex text 7f comes before 80, where a signed reading of the first field would put it after.
    private static readonly Guid Low = Guid.Parse("7f3e2d1c-0b0a-4987-8654-3210fedcba98");
    private static readonly Guid High = Guid.Parse("80a1b2c3-d4e5-46f7-8899-aabbccddeeff");

    private static readonly string[] HashedKey = ["Has Space"];

    [Fact]
    public void A_child_latch_is_named_by_the_childs_ref_as_lowercase_hex() =>
        Assert.Equal("sys.child.7f3e2d1c0b0a498786543210fedcba98", RaiseChildLatch.Name(Low));

    [Fact]
    public void A_wait_group_hashes_its_distinct_refs_in_ordinal_order()
    {
        const string Expected = "sys.wait-group.240cb805fcb05f868886481df23b5482";

        Assert.Equal(Expected, JobContext.GroupDeadlineName([Low, High]));
        Assert.Equal(Expected, JobContext.GroupDeadlineName([High, Low, High]));
    }

    [Theory]
    [InlineData("Has Space", "resize/fe7f156e28538fbf935369e5a734262e")]
    [InlineData("Zürich 7", "resize/a2f1598367bddea4d15d5fd360c811dd")]
    [InlineData("berlin", "resize/berlin")]
    [InlineData("east-berlin", "resize/east-berlin")]
    // A name part neither starts nor ends with a hyphen, nor holds two in a row, and is never empty.
    [InlineData("-lead", "resize/54e05a0bef38bd81404e5a27c05c9124")]
    [InlineData("trail-", "resize/79258a883d3c417b0162b9dc0dc75cc4")]
    [InlineData("a--b", "resize/90827a2e56361a8fd77208d8b32b17de")]
    [InlineData("", "resize/e3b0c44298fc1c149afbf4c8996fb924")]
    public async Task A_map_child_is_named_by_its_group_and_its_key_or_the_keys_hash(string key, string expected)
    {
        var ctx = new RecordingJobContext();

        await ctx.MapAsync("resize", new[] { key }, k => k, _ => new { });

        Assert.Equal(expected, Assert.Single(ctx.Started).Name);
    }

    [Fact]
    public async Task A_readable_key_is_kept_while_the_whole_name_fits()
    {
        var ctx = new RecordingJobContext();
        var fits = new string('k', NameSyntax.ExtendedMaxLength - "resize/".Length);

        await ctx.MapAsync("resize", new[] { fits, fits + "k" }, k => k, _ => new { });

        Assert.Equal("resize/" + fits, ctx.Started[0].Name);
        Assert.Equal("resize/".Length + 32, ctx.Started[1].Name.Length);
    }

    [Fact]
    public async Task A_group_has_95_characters_of_room_beside_a_hashed_key()
    {
        var fits = new RecordingJobContext();
        var over = new RecordingJobContext();

        await fits.MapAsync(new string('g', 95), HashedKey, k => k, _ => new { });
        var thrown = await Assert.ThrowsAsync<ArgumentException>(() => over.MapAsync(new string('g', 96), HashedKey, k => k, _ => new { }));

        Assert.Equal(NameSyntax.ExtendedMaxLength, Assert.Single(fits.Started).Name.Length);
        Assert.Equal("groupName", thrown.ParamName);
        Assert.Empty(over.Started);
    }
}
