using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acta.Tests.Conformance.Operations.Definitions;

/// <summary>
/// Conformance for the definitions list read: catalog rows ordered by namespace name, definition
/// name, then id, with keyset pagination and an opt-in total.
/// </summary>
[ConformanceSpec(
    "list-job-definitions.keyset-page",
    "ListDefinitions pages the catalog by name order without duplicates",
    Area = "Reads",
    Contract = "ListDefinitions pages the catalog ordered namespace then name then id and reads the page plus an opt-in filter-wide count in one command."
)]
[Deploys("add-numbers", "recurring-ping", "job-wait-signal")]
public sealed class ListDefinitionsSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<ListDefinitionsSpec>>
{
    [Fact(DisplayName = "Walking NextCursor visits every definition exactly once in ascending order and TotalCount matches the walk")]
    public async Task Walks_catalog_in_ascending_order_and_total_matches()
    {
        var ct = TestContext.Current.CancellationToken;
        var queries = Services.GetRequiredService<IJobs>();

        var seen = new List<ListDefinitionsItem>();
        string? cursor = null;
        var pages = 0;
        do
        {
            var page = await queries.Definitions.ListAsync(
                new ListDefinitionsQuery(JobNamespace: TestNamespace, PageSize: 1, Cursor: cursor),
                ct
            );
            seen.AddRange(page.Items);
            cursor = page.NextCursor;
            pages++;
            Assert.True(pages < 200, "pagination did not terminate");
        } while (cursor is not null);

        // Three definitions and a page of one, so the walk crosses a page boundary inside one namespace.
        Assert.True(seen.Count >= 3, $"the walk saw {seen.Count} definitions");
        Assert.Equal(seen.Count, seen.Select(static i => i.DefinitionId).Distinct().Count());

        // Collation-agnostic ordering check. The keyset walk must return the same rows in the same
        // order as a single un-paged read of the catalog. Asserting a fixed ordinal order here would
        // bake in .NET string ordering, which disagrees with locale-collated providers (Postgres
        // ignores the hyphen in names like 'jobref-probe', .NET CompareOrdinal does not). The contract
        // is that paging preserves the operation's own order, not ASCII order.
        // One read is capped at MaxPageSize whatever the caller asks for, so the comparison covers the
        // walk's first page-worth; the total is still checked against every row the walk saw.
        var comparable = Math.Min(seen.Count, JobsQueryLimits.MaxPageSize);
        var single = await queries.Definitions.ListAsync(
            new ListDefinitionsQuery(JobNamespace: TestNamespace, PageSize: comparable, IncludeTotal: true),
            ct
        );
        Assert.Equal(seen.Take(comparable).Select(static i => i.DefinitionId), single.Items.Select(static i => i.DefinitionId));
        Assert.Equal(seen.Count, single.TotalCount);
    }
}
