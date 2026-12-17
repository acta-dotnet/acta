using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Operations.Ledger;

/// <summary>
/// Conformance for the events list read: the audit timeline newest first with keyset pagination
/// and a job-scoped opt-in total.
/// </summary>
[ConformanceSpec(
    "list-job-events.keyset-page",
    "ListJobEvents pages a job timeline newest first and scopes totals to a job",
    Area = "Reads",
    Contract = "ListJobEvents pages a job timeline newest first by cursor and reads the page plus an opt-in job-scoped count in one command."
)]
[Deploys("add-numbers")]
public sealed class ListEventsSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<ListEventsSpec>>
{
    [Fact(DisplayName = "A job timeline pages newest first with only that job's events and a job-scoped TotalCount matching the walk")]
    public async Task Lists_a_job_timeline_newest_first_with_job_scoped_total()
    {
        var ct = TestContext.Current.CancellationToken;
        var dialect = Services.GetRequiredService<ISqlDialect>();
        var serializers = Services.GetRequiredService<IJobPayloadSerializerRegistry>();
        var queries = Services.GetRequiredService<IJobs>();

        var payload = serializers.Resolve(JobPayloadFormat.Json.Id).Serialize(new AddNumbers(1, 2));
        var enqueued = (
            await EnqueueTestOps.EnqueueJobsAsync(
                Services,
                [new JobEnqueueValues(NamespaceName: TestNamespace, JobName: "add-numbers", Input: payload)],
                ct
            )
        ).Jobs;
        var jobId = enqueued[0].JobId;
        await Runtime.RunOnceAsync(jobId, ct);

        var seen = new List<ListEventsItem>();
        string? cursor = null;
        var pages = 0;
        do
        {
            var page = await queries.Ledger.ListEventsAsync(new ListEventsQuery(Job: enqueued[0].JobRef, PageSize: 1, Cursor: cursor), ct);
            seen.AddRange(page.Items);
            cursor = page.NextCursor;
            pages++;
            Assert.True(pages < 50, "pagination did not terminate");
        } while (cursor is not null);

        Assert.NotEmpty(seen);
        Assert.All(seen, e => Assert.Equal((EntityKind.Job, jobId), (e.Entity, e.EntityId)));
        for (var i = 1; i < seen.Count; i++)
        {
            var ordered =
                seen[i].CreatedAtUtc < seen[i - 1].CreatedAtUtc
                || (seen[i].CreatedAtUtc == seen[i - 1].CreatedAtUtc && seen[i].EventId < seen[i - 1].EventId);
            Assert.True(ordered, "rows are not in created_at DESC, id DESC order");
        }

        var withTotal = await queries.Ledger.ListEventsAsync(
            new ListEventsQuery(Job: enqueued[0].JobRef, PageSize: 1, IncludeTotal: true),
            ct
        );
        Assert.Equal(seen.Count, withTotal.TotalCount);
    }

    [Fact(
        DisplayName = "IncludeChildren lists a job's events and its direct children's as one timeline, newest first across pages, with their total, and no grandchild's or other job's"
    )]
    public async Task IncludeChildren_lists_the_job_and_its_direct_children_as_one_timeline()
    {
        var ct = TestContext.Current.CancellationToken;
        var input = JobPayload.Json(new AddNumbers(1, 2));
        var parent = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "add-numbers", input), ct);
        var first = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "add-numbers", input, ParentJobId: parent.JobId), ct);
        var second = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "add-numbers", input, ParentJobId: parent.JobId), ct);
        var grandchild = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "add-numbers", input, ParentJobId: first.JobId), ct);
        var other = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "add-numbers", input), ct);
        foreach (var job in new[] { first, grandchild, second, other, parent })
        {
            await Runtime.RunOnceAsync(job.JobId, ct);
        }

        var seen = new List<ListEventsItem>();
        string? cursor = null;
        do
        {
            var page = await Jobs.Ledger.ListEventsAsync(
                new ListEventsQuery(Job: parent.JobRef, IncludeChildren: true, PageSize: 2, Cursor: cursor),
                ct
            );
            seen.AddRange(page.Items);
            cursor = page.NextCursor;
            Assert.True(seen.Count < 200, "pagination did not terminate");
        } while (cursor is not null);

        // Every event of the three jobs, each once, and none of the grandchild's or the unrelated job's.
        var family = new[] { parent.JobId, first.JobId, second.JobId };
        var each = new List<ListEventsItem>();
        foreach (var job in new[] { parent, first, second })
        {
            each.AddRange((await Jobs.Ledger.ListEventsAsync(new ListEventsQuery(Job: job.JobRef, PageSize: 100), ct)).Items);
        }
        Assert.Equal(each.Select(e => e.EventId).Order(), seen.Select(e => e.EventId).Order());
        Assert.Equal(family.Order(), seen.Select(e => e.EntityId).Distinct().Order());
        Assert.Equal(
            seen.OrderByDescending(e => e.CreatedAtUtc).ThenByDescending(e => e.EventId).Select(e => e.EventId),
            seen.Select(e => e.EventId)
        );

        var counted = await Jobs.Ledger.ListEventsAsync(
            new ListEventsQuery(Job: parent.JobRef, IncludeChildren: true, PageSize: 1, IncludeTotal: true),
            ct
        );
        Assert.Equal(seen.Count, counted.TotalCount);

        // A cursor of the family's timeline does not page the job's own, and the flag needs the job it widens.
        await Assert.ThrowsAsync<InvalidPageCursorException>(() =>
            Jobs.Ledger.ListEventsAsync(new ListEventsQuery(Job: parent.JobRef, PageSize: 2, Cursor: counted.NextCursor), ct)
        );
        await Assert.ThrowsAsync<InvalidQueryException>(() => Jobs.Ledger.ListEventsAsync(new ListEventsQuery(IncludeChildren: true), ct));
    }

    [Fact(DisplayName = "ListJobEvents returns the keyset page and the job-scoped total from one command")]
    public async Task Combined_read_returns_page_and_filter_wide_total()
    {
        var ct = TestContext.Current.CancellationToken;
        var dialect = Services.GetRequiredService<ISqlDialect>();
        var serializers = Services.GetRequiredService<IJobPayloadSerializerRegistry>();

        var payload = serializers.Resolve(JobPayloadFormat.Json.Id).Serialize(new AddNumbers(1, 2));
        var enqueued = (
            await EnqueueTestOps.EnqueueJobsAsync(
                Services,
                [new JobEnqueueValues(NamespaceName: TestNamespace, JobName: "add-numbers", Input: payload)],
                ct
            )
        ).Jobs;
        var jobId = enqueued[0].JobId;
        await Runtime.RunOnceAsync(jobId, ct);

        // The job's timeline is fully knowable here (one job, one run), so the combined read's total is
        // pinned to an independently counted value rather than merely bounded against the page size -
        // that bound is true by construction (a page can never exceed its filter's total) and would
        // still pass with a badly wrong TotalCount.
        var expectedTotal = (await Jobs.Ledger.ListEventsAsync(new ListEventsQuery(Job: enqueued[0].JobRef, PageSize: 100), ct))
            .Items
            .Count;

        var page = await Jobs.Ledger.ListEventsAsync(new ListEventsQuery(Job: enqueued[0].JobRef, PageSize: 2, IncludeTotal: true), ct);
        var (rows, total) = (page.Items, page.TotalCount);

        Assert.NotEmpty(rows);
        Assert.True(rows.Count <= 2);
        Assert.All(rows, row => Assert.Equal((EntityKind.Job, jobId), (row.Entity, row.EntityId)));
        Assert.Equal(expectedTotal, total);
        for (var i = 1; i < rows.Count; i++)
        {
            var ordered =
                rows[i].CreatedAtUtc < rows[i - 1].CreatedAtUtc
                || (rows[i].CreatedAtUtc == rows[i - 1].CreatedAtUtc && rows[i].EventId < rows[i - 1].EventId);
            Assert.True(ordered, "combined page rows are not in created_at DESC, id DESC order");
        }
    }

    [Fact(DisplayName = "A timeline whose events share one instant pages every event once")]
    public async Task A_timeline_of_events_at_one_instant_pages_every_event_once()
    {
        var ct = TestContext.Current.CancellationToken;
        var queries = Services.GetRequiredService<IJobs>();
        var payload = Services
            .GetRequiredService<IJobPayloadSerializerRegistry>()
            .Resolve(JobPayloadFormat.Json.Id)
            .Serialize(new AddNumbers(1, 2));
        var job = (
            await EnqueueTestOps.EnqueueJobsAsync(
                Services,
                [new JobEnqueueValues(NamespaceName: TestNamespace, JobName: "add-numbers", Input: payload)],
                ct
            )
        ).Jobs[0];
        // Each control verb records an event, so the timeline has several.
        var operating = queries.As("op");
        foreach (var _ in new[] { 1, 2 })
        {
            Assert.Equal(ControlAction.Applied, (await operating.PauseAsync(job.JobRef, "why", ct: ct)).Action);
            Assert.Equal(ControlAction.Applied, (await operating.ResumeAsync(job.JobRef, "why", ct: ct)).Action);
        }
        // Every event of the namespace lands on one instant, so only the id tells a page's last row from the next.
        await AlertTestOps.AgeEventsPastHorizonAsync(Services, Runtime.RegisteredNamespaceIds[TestNamespace], ct);

        var seen = new List<ListEventsItem>();
        string? cursor = null;
        do
        {
            var page = await queries.Ledger.ListEventsAsync(new ListEventsQuery(Job: job.JobRef, PageSize: 1, Cursor: cursor), ct);
            seen.AddRange(page.Items);
            cursor = page.NextCursor;
            Assert.True(seen.Count < 50, "pagination did not terminate");
        } while (cursor is not null);

        var whole = await queries.Ledger.ListEventsAsync(new ListEventsQuery(Job: job.JobRef, PageSize: 50), ct);
        Assert.True(whole.Items.Count >= 4, $"the job has {whole.Items.Count} events");
        Assert.Single(whole.Items.Select(static e => e.CreatedAtUtc).Distinct());
        Assert.Equal(whole.Items.Select(static e => e.EventId), seen.Select(static e => e.EventId));
    }
}
