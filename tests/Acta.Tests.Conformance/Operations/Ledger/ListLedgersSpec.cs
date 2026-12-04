using Acta.Tests.Conformance.Contracts;
using Xunit;

namespace Acta.Tests.Conformance.Operations.Ledger;

/// <summary>A host lists the ledgers it reaches: its own, read as it loaded it, and the lines of its configuration.</summary>
[ConformanceSpec(
    "list-ledgers.own-then-lines",
    "A host lists its own ledger, then the ledgers its lines name",
    Area = "Reads",
    Contract = "ILedger.ListAsync answers the host's own ledger first and its AddLedger lines by name, pages and filters them by name, and connects to no other ledger."
)]
public sealed class ListLedgersSpec : LedgerSpecBase
{
    private const string Us = "https://us.internal/acta/api";

    [Theory(DisplayName = "A host with no line lists its own ledger alone, under its name or under none")]
    [InlineData(null)]
    [InlineData("eu")]
    public async Task A_host_with_no_line_lists_its_own_ledger(string? ledgerName)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await StartHostAsync(ns: null, ledgerName, ct);

        var page = await host.Jobs.Ledger.ListAsync(new ListLedgersQuery(IncludeTotal: true), ct);

        Assert.Equal([new ListLedgersItem(ledgerName, IsHome: true, ApiUrl: null)], page.Items);
        Assert.Equal((false, null, 1L), (page.HasMore, page.NextCursor, page.TotalCount));
    }

    [Fact(DisplayName = "The host's own ledger comes first, then its lines by name, each with the URL its line gave")]
    public async Task The_hosts_own_ledger_comes_first_then_its_lines_by_name()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await StartFleetAsync(ct);

        var page = await host.Jobs.Ledger.ListAsync(new ListLedgersQuery(), ct);

        Assert.Equal(Fleet, page.Items);
        Assert.Equal((false, null), (page.HasMore, page.TotalCount));
    }

    [Theory(DisplayName = "Pages walk every ledger once, in the list's order, each page full but the last")]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Pages_walk_every_ledger_once(int pageSize)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await StartFleetAsync(ct);
        var pages = new List<ListLedgersResponse>();

        string? cursor = null;
        do
        {
            pages.Add(await host.Jobs.Ledger.ListAsync(new ListLedgersQuery(PageSize: pageSize, Cursor: cursor, IncludeTotal: true), ct));
            cursor = pages[^1].NextCursor;
        } while (cursor is not null);

        Assert.Equal(Fleet, pages.SelectMany(page => page.Items));
        Assert.Equal(Fleet.Chunk(pageSize).Select(chunk => chunk.Length), pages.Select(page => page.Items.Count));
        Assert.All(pages, page => Assert.Equal((pageSize, 4L), (page.PageSize, page.TotalCount)));
        Assert.Equal(pages.Select((_, index) => index < pages.Count - 1), pages.Select(page => page.HasMore));
    }

    [Fact(DisplayName = "A cursor resumes only the list it came from: under a name it is refused")]
    public async Task A_cursor_is_refused_under_another_filter()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await StartFleetAsync(ct);
        var first = await host.Jobs.Ledger.ListAsync(new ListLedgersQuery(PageSize: 1), ct);

        await Assert.ThrowsAsync<InvalidPageCursorException>(() =>
            host.Jobs.Ledger.ListAsync(new ListLedgersQuery(LedgerName: "us", Cursor: first.NextCursor), ct)
        );
    }

    [Fact(DisplayName = "A host that reaches a ledger by its API and has no name of its own does not start")]
    public async Task A_host_with_an_API_line_and_no_name_does_not_start()
    {
        var ct = TestContext.Current.CancellationToken;

        var thrown = await Assert.ThrowsAsync<Microsoft.Extensions.Options.OptionsValidationException>(() =>
            StartHostAsync(ns: null, ledgerName: null, ct, j => j.AddLedger("us", l => l.UseApi(Us)))
        );

        Assert.Contains("SqlProviderOptions.LedgerName", thrown.Message, StringComparison.Ordinal);
    }

    [Fact(DisplayName = "A name answers the one ledger of that name, the host's own or a line's, and any other text answers none")]
    public async Task A_name_answers_the_one_ledger_of_that_name()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await StartFleetAsync(ct);

        async Task<IReadOnlyList<ListLedgersItem>> NamedAsync(string name) =>
            (await host.Jobs.Ledger.ListAsync(new ListLedgersQuery(LedgerName: name), ct)).Items;

        Assert.Equal([Fleet[0]], await NamedAsync("eu"));
        Assert.Equal([Fleet[1]], await NamedAsync("ap-south"));
        Assert.Equal([Fleet[3]], await NamedAsync("us"));
        Assert.Empty(await NamedAsync("zz"));
        Assert.Empty(await NamedAsync("US"));
        Assert.Empty(await NamedAsync("not a name"));
    }

    [Fact(DisplayName = "A host that started before its ledger was named finds it by its name, and lists it named after that")]
    public async Task A_host_that_started_before_the_name_finds_its_ledger_by_name()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await StartHostAsync(ns: null, ledgerName: null, ct);
        Assert.Empty((await host.Jobs.Ledger.ListAsync(new ListLedgersQuery(LedgerName: "prod"), ct)).Items);
        // Another process names the ledger: this host still holds the row it loaded.
        Assert.Equal(0, (await DeployAsync(Unique("named"), "prod", ct)).ExitCode);
        Assert.Null(Assert.Single((await host.Jobs.Ledger.ListAsync(new ListLedgersQuery(), ct)).Items).LedgerName);

        var named = await host.Jobs.Ledger.ListAsync(new ListLedgersQuery(LedgerName: "prod"), ct);

        var home = new ListLedgersItem("prod", IsHome: true, ApiUrl: null);
        Assert.Equal([home], named.Items);
        Assert.Equal([home], (await host.Jobs.Ledger.ListAsync(new ListLedgersQuery(), ct)).Items);
    }

    [Fact(DisplayName = "Asked through a line's ledger, the list is still the host's, and nothing connects to that ledger")]
    public async Task Asked_through_a_line_the_list_is_the_hosts()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await StartFleetAsync(ct);

        // The line's schema does not exist: a connection to it would be refused.
        var page = await host.Jobs.For("apac").Ledger.ListAsync(new ListLedgersQuery(), ct);

        Assert.Equal(Fleet, page.Items);
    }

    // The fleet as its host lists it: the host's own ledger eu, then ap-south and us by their APIs and apac by its
    // database. The hyphen sorts ap-south before apac by its bytes, and after it in a dictionary's order.
    private static readonly ListLedgersItem[] Fleet =
    [
        new("eu", IsHome: true, ApiUrl: null),
        new("ap-south", IsHome: false, ApiUrl: "https://ap-south.internal:8443/jobs"),
        new("apac", IsHome: false, ApiUrl: null),
        new("us", IsHome: false, ApiUrl: Us),
    ];

    private Task<Acta.Testing.IActaTestHost> StartFleetAsync(CancellationToken ct)
    {
        var absent = Unique("line").Replace('-', '_');
        return StartHostAsync(ns: null, "eu", ct, j =>
        {
            j.AddLedger("US", l => l.UseApi(Us + "/"));
            j.AddLedger("ap-south", l => l.UseApi("HTTPS://AP-South.internal:8443/jobs"));
            Fixture.ApplyPeer(j, "apac", absent);
        });
    }
}
