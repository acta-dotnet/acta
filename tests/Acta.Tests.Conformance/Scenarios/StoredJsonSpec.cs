using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Scenarios;

/// <summary>
/// A value the serializer writes is stored as the compact JSON text it was written as, with only the escapes JSON asks
/// for, in every column that holds one, and an operator view returns that text. The letters outside ASCII are what a
/// view has to read as UTF-8 whatever code page its database has.
/// </summary>
[ConformanceSpec(
    "schema.stored-json",
    "Stored JSON reads as it was written",
    Area = "Schema",
    Contract = "A value Acta serializes is stored as compact UTF-8 JSON with only the escapes JSON requires, and each operator view returns that text."
)]
[Deploys("stored-json-probe", "stored-json-scheduled")]
public sealed class StoredJsonSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<StoredJsonSpec>>
{
    private static readonly StoredNote Note = new(StoredJsonProbe.Text);

    private const string Stored = """{"message":"Vončina's <b> 1+1 & 日本 \"q\" \\"}""";

    private int NamespaceId => Runtime.RegisteredNamespaceIds[TestNamespace];

    [Fact(
        DisplayName = "An input, a variable, a step's result, a signal's value, a note's detail, a result and a default input hold the text as written, and the views read it back"
    )]
    public async Task Every_value_column_holds_the_text_as_written()
    {
        var ct = TestContext.Current.CancellationToken;
        var job = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "stored-json-probe", JobPayload.Json(Note)), ct);

        // The same value from an application's own options, which escape and indent, is the same raise.
        var escaping = new JsonJobPayloadSerializer(
            new JsonSerializerOptions(JsonSerializerDefaults.Web)
            {
                Encoder = JavaScriptEncoder.Default,
                WriteIndented = true,
                TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
            }
        );
        Assert.Equal(ControlAction.Applied, (await Jobs.RaiseSignalAsync(job, "review", JobPayload.Json(Note), ct)).Action);
        Assert.Equal(ControlAction.AlreadyInState, (await Jobs.RaiseSignalAsync(job, "review", escaping.Serialize(Note), ct)).Action);
        Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(job, ct));

        var row = await ReadJobAsync(job.JobId, ct);
        var steps = await Db.From<StepEntity>().Where(s => s.JobId == job.JobId).ToListAsync(ct);
        var checkpoints = await Db.From<CheckpointEntity>().Where(c => c.JobId == job.JobId).ToListAsync(ct);
        var definitions = await Db.From<DefinitionEntity>()
            .Where(d => d.NamespaceId == NamespaceId && d.DefinitionName == "stored-json-scheduled")
            .ToListAsync(ct);
        byte[]?[] stored =
        [
            row.Job.Input,
            row.JobState.Result,
            Assert.Single(steps).Result,
            Assert.Single(checkpoints, c => c.CheckpointName == "note").Value,
            Assert.Single(checkpoints, c => c.CheckpointName == "review").Value,
            (await ReadSingleEventAsync(job.JobId, EventCode.JobNoteRecorded, ct)).Details,
            Assert.Single(definitions).DefaultInput,
        ];
        Assert.All(stored, bytes => Assert.Equal(Stored, Encoding.UTF8.GetString(bytes!)));

        var own = $"job_id = {job.JobId}";
        var scheduled = $"namespace_name = '{TestNamespace}' AND definition_name = 'stored-json-scheduled'";
        var note = $"entity_code = {(int)EntityCode.Job} AND entity_id = {job.JobId} AND event_code = {(int)EventCode.JobNoteRecorded}";
        string[] read =
        [
            .. await ViewTextAsync("jobs_view", "input_text", own, ct),
            .. await ViewTextAsync("jobs_view", "result_text", own, ct),
            .. await ViewTextAsync("steps_view", "result_text", own, ct),
            .. await ViewTextAsync("checkpoints_view", "value_text", own, ct),
            .. await ViewTextAsync("events_view", "details_text", note, ct),
            .. await ViewTextAsync("definitions_view", "default_input_text", scheduled, ct),
        ];
        Assert.Equal(stored.Length, read.Length);
        Assert.All(read, text => Assert.Equal(Stored, text));
    }

    private async Task<List<string>> ViewTextAsync(string view, string column, string own, CancellationToken ct)
    {
        await using var connection = await Db.OpenConnectionAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {column} FROM {Db.Qualify(view)} WHERE {own} AND {column} IS NOT NULL";
        await using var reader = await command.ExecuteReaderAsync(ct);
        var texts = new List<string>();
        while (await reader.ReadAsync(ct))
        {
            texts.Add(reader.GetString(0));
        }

        return texts;
    }
}
