using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acta.Tests.Conformance.Operations.Workers;

/// <summary>
/// Conformance for the workers list read: worker rows ordered most recently seen first with keyset
/// pagination and an opt-in total.
/// </summary>
[ConformanceSpec(
    "list-workers.keyset-page",
    "ListWorkers pages workers most recently seen first without duplicates",
    Area = "Reads",
    Contract = "ListWorkers pages worker rows newest seen first by cursor and reads the page plus an opt-in filter-wide count in one command."
)]
[Deploys("add-numbers")]
public sealed class ListWorkersSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<ListWorkersSpec>>
{
    [Fact(DisplayName = "Walking NextCursor visits every worker once in descending last-seen order with a TotalCount matching the walk")]
    public async Task Walks_workers_in_descending_last_seen_order()
    {
        var ct = TestContext.Current.CancellationToken;
        var queries = Services.GetRequiredService<IJobs>();

        await WorkerTestOps.StartAsync(Services, TestNamespace, "test", null, "host-b", "v2", "engine-b", ".NET test", 1002, 8, ct);
        await WorkerTestOps.StartAsync(Services, TestNamespace, "test", null, "host-c", "v3", "engine-c", ".NET test", 1003, 16, ct);

        var seen = new List<ListWorkersItem>();
        string? cursor = null;
        var pages = 0;
        do
        {
            var page = await queries.Workers.ListAsync(new ListWorkersQuery(JobNamespace: TestNamespace, PageSize: 1, Cursor: cursor), ct);
            seen.AddRange(page.Items);
            cursor = page.NextCursor;
            pages++;
            Assert.True(pages < 50, "pagination did not terminate");
        } while (cursor is not null);

        Assert.True(seen.Count >= 3, $"expected at least 3 workers, saw {seen.Count}");
        Assert.Equal(seen.Count, seen.Select(static w => w.WorkerId).Distinct().Count());
        for (var i = 1; i < seen.Count; i++)
        {
            var ordered =
                seen[i].LastSeenAtUtc < seen[i - 1].LastSeenAtUtc
                || (seen[i].LastSeenAtUtc == seen[i - 1].LastSeenAtUtc && seen[i].WorkerId < seen[i - 1].WorkerId);
            Assert.True(ordered, "rows are not in last_seen DESC, id DESC order");
        }

        var withTotal = await queries.Workers.ListAsync(
            new ListWorkersQuery(JobNamespace: TestNamespace, PageSize: 1, IncludeTotal: true),
            ct
        );
        Assert.Equal(seen.Count, withTotal.TotalCount);
    }

    [Fact(DisplayName = "ListWorkers returns the keyset page and the filter-wide total from one command")]
    public async Task Combined_read_returns_page_and_filter_wide_total()
    {
        var ct = TestContext.Current.CancellationToken;

        Task<(int NamespaceId, int WorkerId)> StartAsync(string host, string engine, int executors) =>
            WorkerTestOps.StartAsync(Services, TestNamespace, "test", null, host, "v2", engine, ".NET test", 1002, executors, ct);
        var b = (await StartAsync("host-b", "engine-b", 8)).WorkerId;
        var c = (await StartAsync("host-c", "engine-c", 16)).WorkerId;

        var page = await Services
            .GetRequiredService<IJobs>()
            .Workers.ListAsync(new ListWorkersQuery(TestNamespace, PageSize: 2, IncludeTotal: true), ct);
        var rows = page.Items;

        Assert.Equal(2, rows.Count);
        Assert.True(page.TotalCount >= 3, $"expected filter-wide total of at least 3, saw {page.TotalCount}");

        // The namespace's third worker is the fixture's own, so a page of two shows at least one of the two started
        // here. Which one is the sort's to say: starts in one instant are ordered by their ids.
        var shown = rows.First(r => r.WorkerId == b || r.WorkerId == c);
        var (engine, executors) = shown.WorkerId == b ? ("engine-b", 8) : ("engine-c", 16);
        Assert.Equal(engine, shown.EngineVersion);
        Assert.Equal(".NET test", shown.DotnetVersion);
        Assert.Equal(1002, shown.ProcessId);
        Assert.Equal(executors, shown.MaxConcurrentExecutors);

        for (var i = 1; i < rows.Count; i++)
        {
            var earlier = rows[i - 1];
            var current = rows[i];
            Assert.True(
                current.LastSeenAtUtc < earlier.LastSeenAtUtc
                    || (current.LastSeenAtUtc == earlier.LastSeenAtUtc && current.WorkerId < earlier.WorkerId),
                "combined page rows are not in last_seen_at_utc DESC, id DESC order"
            );
        }
    }
}
