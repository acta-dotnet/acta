using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Operations.Definitions;

/// <summary>Conformance for the input-template read: the stored definition answers, on a host with or without the job's code.</summary>
[ConformanceSpec(
    "get-definition-input-template.manifest",
    "The input template comes from the stored definition",
    Area = "Reads",
    Contract = "GetDefinitionInputTemplate answers a deployed job's input type, format, and JSON skeleton from its stored definition on any host, and null for a job with none."
)]
[Deploys("add-numbers", "job-wait-signal")]
public sealed class GetDefinitionInputTemplateSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<GetDefinitionInputTemplateSpec>>
{
    [Fact(DisplayName = "A Json job reports its input type, format, and a skeleton of its members")]
    public async Task Json_job_reports_its_template()
    {
        var template = await Operations.Definitions.GetInputTemplateAsync(
            TestNamespace,
            "add-numbers",
            TestContext.Current.CancellationToken
        );

        Assert.NotNull(template);
        Assert.Equal(typeof(AddNumbers).FullName, template.InputTypeName);
        Assert.Equal(JobPayloadFormat.Json, template.InputFormat);
        Assert.Equal("""{"left":0,"right":0}""", template.TemplateJson);
    }

    [Fact(DisplayName = "A job that takes no input reports the NoInput type and no skeleton")]
    public async Task No_input_job_has_no_template()
    {
        var template = await Operations.Definitions.GetInputTemplateAsync(
            TestNamespace,
            "job-wait-signal",
            TestContext.Current.CancellationToken
        );

        Assert.NotNull(template);
        Assert.Equal(typeof(NoInput).FullName, template.InputTypeName);
        Assert.Null(template.TemplateJson);
    }

    [Fact(DisplayName = "An unknown job or a namespace no deploy wrote reads null")]
    public async Task Unregistered_job_reads_null()
    {
        var ct = TestContext.Current.CancellationToken;
        Assert.Null(await Operations.Definitions.GetInputTemplateAsync(TestNamespace, "no-such-job", ct));
        Assert.Null(await Operations.Definitions.GetInputTemplateAsync(Unique("other-ns"), "add-numbers", ct));
    }

    [Fact(DisplayName = "A definition another build deployed answers its stored template on a host without its descriptor")]
    public async Task Stored_definition_alone_answers_its_template()
    {
        var ct = TestContext.Current.CancellationToken;
        var jobName = Unique("stored-only");
        // The descriptor exists only in this registration, as in another build's deploy: this host's manifest never held it.
        var descriptor = TestJobsManifest.Descriptors.Descriptors.Single(d => d.JobName == "add-numbers") with
        {
            JobName = jobName,
            InputTemplateJson = """{"left":0,"right":0,"note":"café"}""",
        };
        await DefinitionTestOps.RegisterAsync(Services, Runtime.RegisteredNamespaceIds[TestNamespace], [descriptor], ct);
        Assert.Null(Services.GetRequiredService<JobDescriptorRegistry>().Find(TestNamespace, jobName));

        var template = await Operations.Definitions.GetInputTemplateAsync(TestNamespace, jobName, ct);

        Assert.NotNull(template);
        Assert.Equal(
            (typeof(AddNumbers).FullName, JobPayloadFormat.Json, descriptor.InputTemplateJson),
            (template.InputTypeName, template.InputFormat, template.TemplateJson)
        );
    }
}
