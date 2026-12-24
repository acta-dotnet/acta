using System.Text;
using System.Text.Json;
using Acta.Tests.Runtime;
using Microsoft.Extensions.DependencyInjection;
using TestJobs;
using Xunit;

namespace Acta.Tests.Jobs;

/// <summary>
/// <see cref="IJobs.CreateRequest{TInput}(TInput, Action{JobEnqueueOptionsBuilder})"/> and its two call forms: each answers
/// the request the matching typed enqueue writes, and reaches no database.
/// </summary>
public sealed class CreateRequestTests
{
    private static readonly string Ns = TestJobsManifest.Descriptors.JobNamespace;

    private static readonly IJobs Jobs = ScriptedSession.Unreachable.GetRequiredService<IJobs>();

    [Fact]
    public void An_input_routes_by_its_type_and_carries_the_options()
    {
        var request = Jobs.CreateRequest(new AddNumbers(2, 3), o =>
            o.IdempotencyKey("add-numbers:order-7")
                .CorrelationKey("import-1")
                .ConcurrencyKey("ledger")
                .Lane("customer-42")
                .Priority(JobPriority.High)
                .Delayed(TimeSpan.FromMinutes(1))
                .Tag("source", "import")
                .ParentJobId(9)
                .TenantName("acme", overrideParent: true)
        );

        Assert.Equal((Ns, "add-numbers"), (request.JobNamespace, request.JobName));
        Assert.Equal("""{"left":2,"right":3}""", Text(request));
        Assert.Equal("add-numbers:order-7", request.IdempotencyKey);
        Assert.Equal("import-1", request.CorrelationKey);
        Assert.Equal("ledger", request.ConcurrencyKey);
        Assert.Equal("customer-42", request.Lane);
        Assert.Equal(JobPriority.High, request.Priority);
        Assert.Equal((60, (DateTime?)null), (request.DelaySeconds, request.NextRunAtUtc));
        Assert.Equal([new TagInput("source", "import")], request.Tags);
        Assert.Equal(9, request.ParentJobId);
        Assert.Equal(("acme", true), (request.TenantName, request.OverrideParentTenant));
    }

    [Fact]
    public void Both_call_forms_name_their_job_and_a_no_input_call_carries_no_payload()
    {
        var withResult = Jobs.CreateRequest(TestJobsManifest.AddNumbers(new AddNumbers(4, 5)), o => o.IdempotencyKey("k"));
        var withoutResult = Jobs.CreateRequest(TestJobsManifest.PolicyProbe(new PolicyProbe("note")), o => o.JobNamespace("elsewhere"));
        var withoutInput = Jobs.CreateRequest(TestJobsManifest.Cancellable());

        Assert.Equal((Ns, "add-numbers", "k"), (withResult.JobNamespace, withResult.JobName, withResult.IdempotencyKey));
        Assert.Equal("""{"left":4,"right":5}""", Text(withResult));
        Assert.Equal(("elsewhere", "policy-probe"), (withoutResult.JobNamespace, withoutResult.JobName));
        Assert.Equal("""{"note":"note"}""", Text(withoutResult));
        Assert.Equal(new EnqueueJobRequest(Ns, "cancellable"), withoutInput);
    }

    [Fact]
    public void Named_arguments_reach_the_same_job()
    {
        var expected = (Ns, "add-numbers", "k", """{"left":1,"right":2}""");

        Assert.Equal(expected, Read(Jobs.CreateRequest(configure: o => o.IdempotencyKey("k"), input: new AddNumbers(1, 2))));
        Assert.Equal(
            expected,
            Read(Jobs.CreateRequest(configure: o => o.IdempotencyKey("k"), job: TestJobsManifest.AddNumbers(new AddNumbers(1, 2))))
        );
        // Named "input:", a generated call binds to the input form, which still takes the job the call names.
        Assert.Equal(
            expected,
            Read(Jobs.CreateRequest(input: TestJobsManifest.AddNumbers(new AddNumbers(1, 2)), configure: o => o.IdempotencyKey("k")))
        );

        static (string, string, string?, string) Read(EnqueueJobRequest request) =>
            (request.JobNamespace, request.JobName, request.IdempotencyKey, Text(request));
    }

    [Fact]
    public void The_options_callback_runs_once()
    {
        var runs = new int[3];

        Jobs.CreateRequest(new AddNumbers(1, 2), _ => runs[0]++);
        Jobs.CreateRequest(TestJobsManifest.PolicyProbe(new PolicyProbe("note")), _ => runs[1]++);
        Jobs.CreateRequest(TestJobsManifest.AddNumbers(new AddNumbers(1, 2)), _ => runs[2]++);

        Assert.Equal([1, 1, 1], runs);
    }

    [Fact]
    public void The_input_is_written_by_the_registered_serializer()
    {
        var upperCase = new JsonJobPayloadSerializer(
            new JsonSerializerOptions(JsonJobPayloadSerializer.DefaultJsonOptions)
            {
                PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseUpper,
            }
        );
        using var services = new ScriptedSession(static _ => throw new NotSupportedException()).Services(acta =>
            acta.Services.AddSingleton<IJobPayloadSerializer>(upperCase)
        );

        var request = services.GetRequiredService<IJobs>().CreateRequest(new AddNumbers(1, 2));

        Assert.Equal("""{"LEFT":1,"RIGHT":2}""", Text(request));
    }

    private static string Text(EnqueueJobRequest request) => Encoding.UTF8.GetString(request.Input.Data.Span);
}
