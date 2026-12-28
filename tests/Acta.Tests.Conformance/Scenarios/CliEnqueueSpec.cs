using System.Text;
using System.Text.Json;
using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Xunit;

namespace Acta.Tests.Conformance.Scenarios;

/// <summary>
/// Conformance for <c>jobs enqueue</c>, run through the CLI host on the container an application builds: the job it
/// stores runs, and a refusal, the reader's or the database's, stores nothing.
/// </summary>
[ConformanceSpec(
    "cli.enqueue",
    "The CLI enqueues a job whose input its handler can read",
    Area = "Control",
    Contract = "The CLI enqueues a job with its input as typed under its key and tenant, and stores nothing when the input or the enqueue is refused."
)]
[Deploys("add-numbers", "format-invoice")]
public sealed class CliEnqueueSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<CliEnqueueSpec>>
{
    [Fact(DisplayName = "Enqueue stores the input as typed under its key and tenant, the job runs, and a repeated key answers that job")]
    public async Task Enqueue_stores_a_job_that_runs_and_a_repeated_key_answers_it()
    {
        var ct = TestContext.Current.CancellationToken;
        const string typed = """{ "left": 2,  "right": 3 }""";
        var (key, tenant) = (Unique("cli-enqueue"), Unique("cli-tenant"));
        await Jobs.Tenants.RegisterAsync(tenant, ct: ct);

        var first = await RunAsync(["enqueue", Job, "--input", typed, "--key", key, "--tenant", tenant, "--json"], ct);

        Assert.Equal((0, ""), (first.Exit, first.Error));
        var answer = JsonElement.Parse(first.Output);
        Assert.Equal("inserted", answer.GetProperty("action").GetString());
        var jobRef = JobRef.Parse(answer.GetProperty("jobRef").GetString()!);
        var job = (await Jobs.GetAsync(jobRef, ct))!;
        Assert.Equal((key, tenant, "add-numbers"), (job.IdempotencyKey, job.TenantName, job.JobName));
        Assert.Equal(typed, await InputAsync(jobRef, ct));
        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(job.JobId, ct));

        var repeated = await RunAsync(
            ["enqueue", Job, "--input", """{"left":9,"right":9}""", "--key", key, "--tenant", tenant, "--json"],
            ct
        );

        Assert.Equal((0, ""), (repeated.Exit, repeated.Error));
        var match = JsonElement.Parse(repeated.Output);
        Assert.Equal("deduplicated", match.GetProperty("action").GetString());
        Assert.Equal(answer.GetProperty("jobRef").GetString(), match.GetProperty("jobRef").GetString());
        Assert.Equal(typed, await InputAsync(jobRef, ct));
    }

    [Fact(DisplayName = "An input the job's type cannot read, or a name it does not have, exits 64 and stores nothing")]
    public async Task A_refused_input_stores_nothing()
    {
        var ct = TestContext.Current.CancellationToken;
        var key = Unique("cli-refused");

        var typo = await RunAsync(["enqueue", Job, "--input", """{"left":2,"rihgt":3}""", "--key", key], ct);
        Assert.Equal((64, ""), (typo.Exit, typo.Output));
        Assert.Contains("'rihgt'", typo.Error, StringComparison.Ordinal);

        var wrongType = await RunAsync(["enqueue", Job, "--input", """{"left":2,"right":"three"}""", "--key", key], ct);
        Assert.Equal((64, ""), (wrongType.Exit, wrongType.Output));
        Assert.Contains("$.right", wrongType.Error, StringComparison.Ordinal);

        // A handler of several parameters has a generated reader, which skips an unknown name on a worker.
        const string misspelled = """{"invoiceId":7,"custmer":"north"}""";
        var parameter = await RunAsync(["enqueue", $"{TestNamespace}/format-invoice", "--input", misspelled, "--key", key], ct);
        Assert.Equal((64, ""), (parameter.Exit, parameter.Output));
        Assert.Contains("'custmer'", parameter.Error, StringComparison.Ordinal);

        Assert.Null(await Jobs.GetAsync(JobLookup.ByIdempotencyKey(TestNamespace, key), ct));
    }

    [Fact(DisplayName = "An enqueue the database refuses exits one with its reason and stores nothing")]
    public async Task An_enqueue_the_database_refuses_exits_one()
    {
        var ct = TestContext.Current.CancellationToken;
        var key = Unique("cli-rejected");
        const string input = """{"left":2,"right":3}""";

        string[] forNobody = ["--tenant", Unique("no-such-tenant")];
        var unknownTenant = await RunAsync(["enqueue", Job, "--input", input, "--key", key, .. forNobody], ct);
        Assert.Equal((1, ""), (unknownTenant.Exit, unknownTenant.Output));
        Assert.Contains("unknown tenant", unknownTenant.Error, StringComparison.Ordinal);

        // A definition nobody deployed: this process cannot read its input either, and says that first.
        var unknownJob = await RunAsync(["enqueue", $"{TestNamespace}/no-such-job", "--input", input, "--key", key], ct);
        Assert.Equal((1, ""), (unknownJob.Exit, unknownJob.Output));
        Assert.StartsWith("The input was not checked: ", unknownJob.Error, StringComparison.Ordinal);
        Assert.Contains("unknown namespace or job", unknownJob.Error, StringComparison.Ordinal);

        Assert.Null(await Jobs.GetAsync(JobLookup.ByIdempotencyKey(TestNamespace, key), ct));
    }

    private string Job => $"{TestNamespace}/add-numbers";

    private async Task<string> InputAsync(JobRef job, CancellationToken ct) =>
        Encoding.UTF8.GetString((await Jobs.GetInputAsync(job, ct))!.Input.Data.Span);

    private async Task<(int Exit, string Output, string Error)> RunAsync(string[] args, CancellationToken ct)
    {
        var (output, error) = (new StringWriter(), new StringWriter());
        var exit = await new CliCommandHost(new CliInvocation(args, [TestNamespace]), Services).RunAsync(output, error, ct);
        return (exit, output.ToString(), error.ToString());
    }
}
