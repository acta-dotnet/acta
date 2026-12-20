using System.Xml.Linq;
using Acta.Tests.Conformance.Sql;
using Acta.Tests.Conformance.SqlServer.Testing;
using Acta.Tests.Conformance.Testing;
using Microsoft.Data.SqlClient;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.SqlServer.Features.Execution;

/// <summary>
/// The actual plan of ListStaleJobChildLatches, returned by STATISTICS XML: the read starts from the pending latches
/// and seeks every other row by its key, before the namespace holds a job and once it is crowded with them. A plan
/// that ranged over the namespace's jobs would wait on the row of an enqueue still open, with read committed snapshot
/// off.
/// </summary>
[Deploys("add-numbers", "job-child-echo", "job-parent-one")]
public sealed class SqlServerStaleLatchPlanTests : ActaRuntimeTestBase<ConformanceFixture, JobsOf<SqlServerStaleLatchPlanTests>>
{
    private const int CrowdingJobs = 300;

    private static readonly XNamespace Showplan = ShowplanXml.Namespace;

    private static readonly (string? Table, string? Index)[] KeySeeks =
    [
        ("[jobs]", "[pk_jobs]"),
        ("[jobs]", "[ux_jobs_ref]"),
        ("[jobs_state]", "[pk_jobs_state]"),
    ];

    // The statistics of the class's own tables are what the fact refreshes and the optimizer reads.
    protected override bool OwnSchema => true;

    [Fact(DisplayName = "ListStaleJobChildLatches starts from the pending latches and seeks each row by its key, beside an open enqueue")]
    public async Task Stale_latch_read_starts_from_the_pending_latches_and_seeks_each_row()
    {
        var ct = TestContext.Current.CancellationToken;
        var ns = Runtime.RegisteredNamespaceIds[TestNamespace];

        AssertSoughtFromPendingLatches(await PlanAsync(ns, ct));

        await Jobs.EnqueueJobsAsync(
            [
                .. Enumerable
                    .Range(0, CrowdingJobs)
                    .Select(i => new EnqueueJobRequest(
                        TestNamespace,
                        "add-numbers",
                        JobPayload.Json(new AddNumbers(i, 1)),
                        DelaySeconds: 3600
                    )),
            ],
            ct
        );
        var parent = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-parent-one", JobPayload.None), ct);
        Assert.Equal(RunOnceStatus.Suspended, await Runtime.RunOnceAsync(parent, ct));
        foreach (var table in (string[])["jobs", "jobs_state", "checkpoints"])
        {
            await Db.ExecuteRawAsync($"UPDATE STATISTICS {{schema}}.{table} WITH FULLSCAN", ct);
        }

        // An application's enqueue left open in the crowded namespace: a job of its own, and a second child of the parent.
        await using var connection = await Db.OpenConnectionAsync(ct);
        await using var application = await connection.BeginTransactionAsync(ct);
        var open = new EnqueueJobRequest(TestNamespace, "add-numbers", JobPayload.Json(new AddNumbers(1, 2)));
        await Jobs.EnqueueAsync(application, open, ct);
        await Jobs.EnqueueAsync(application, open with { ParentJobId = parent.JobId }, ct);

        Assert.NotEqual(0, AssertSoughtFromPendingLatches(await PlanAsync(ns, ct).WaitAsync(SpecWaits.Gate, ct)));
        await application.RollbackAsync(ct);
    }

    private async Task<XDocument> PlanAsync(int ns, CancellationToken ct)
    {
        await using var conn = new SqlConnection(Schema.ConnectionString);
        await conn.OpenAsync(ct);
        await using (var statistics = new SqlCommand("SET STATISTICS XML ON", conn))
        {
            await statistics.ExecuteNonQueryAsync(ct);
        }

        var sql = SchemaQualifier.Render(ProviderSqlResources.Read("mssql", "ListStaleJobChildLatches"), DbProvider.SqlServer, Db.Schema);
        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("@p_namespace_id", ns);
        var plan = Assert.Single(await ShowplanXml.ReadPlansAsync(cmd, ct));
        // The actual plan stays in the run's log, as the evidence of what the server chose.
        TestContext.Current.TestOutputHelper?.WriteLine(plan.ToString(SaveOptions.DisableFormatting));
        return plan;
    }

    /// <summary>
    /// The plan's first read is the pending-latch index, every read after it is a seek of a key, and the jobs table
    /// gives up two rows a latch at most: the child's, through ux_jobs_ref and then pk_jobs. Answers the latches read,
    /// which count those earlier runs left in the class's tables.
    /// </summary>
    private static int AssertSoughtFromPendingLatches(XDocument plan)
    {
        var reads = plan.Descendants(Showplan + "RelOp")
            .Select(op => (Op: op, Object: op.Elements().Elements(Showplan + "Object").FirstOrDefault()))
            .Where(read => read.Object is not null)
            .Select(read =>
                (
                    read.Op,
                    Table: (string?)read.Object!.Attribute("Table"),
                    Index: (string?)read.Object.Attribute("Index"),
                    Seek: ((string?)read.Op.Attribute("PhysicalOp") ?? "").Contains("Seek", StringComparison.Ordinal)
                )
            )
            .ToList();

        Assert.Equal(("[checkpoints]", "[ix_checkpoints_pending_latches]"), (reads[0].Table, reads[0].Index));
        Assert.All(reads.Skip(1), read =>
        {
            Assert.True(read.Seek, $"{read.Table} is read through {read.Index} by a scan.");
            Assert.Contains((read.Table, read.Index), KeySeeks);
        });
        var latches = ShowplanXml.Counter(reads[0].Op, "ActualRowsRead");
        Assert.InRange(
            reads.Where(read => read.Table == "[jobs]").Sum(read => ShowplanXml.Counter(read.Op, "ActualRowsRead")),
            0,
            2 * latches
        );
        return latches;
    }
}
