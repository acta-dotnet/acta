using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Xunit;

namespace Acta.Tests.Wire;

/// <summary>
/// Acta's JSON payload serializer writes a ref bare and reads it in either form, in each mode it builds: the reflection
/// resolver, an application's source-generated context, and the reflection-free chain a Native AOT build uses.
/// </summary>
public sealed partial class JsonPayloadRefTests
{
    private const string Ledger = "eu";

    private static readonly JobRef Job = new(Guid.CreateVersion7(), Ledger);
    private static readonly WorkerRef Worker = new(Guid.CreateVersion7(), Ledger);
    private static readonly AlertRef Alert = new(Guid.CreateVersion7(), Ledger);

    private static readonly Refs Addressed = new(Job, Worker, Alert, Job, null, [Job, Job.Bare], [Alert]);

    [Theory]
    [InlineData("reflection")]
    [InlineData("context")]
    [InlineData("reflection-free")]
    public void A_payload_of_addressed_refs_is_written_bare_and_reads_back_bare(string mode)
    {
        var json = Serializer(mode);

        var payload = json.Serialize(Addressed);
        var read = json.Deserialize<Refs>(payload);

        Assert.Equal(
            $$"""{"job":"{{Job.Bare}}","worker":"{{Worker.Bare}}","alert":"{{Alert.Bare}}","maybe":"{{Job.Bare}}","none":null,"jobs":["{{Job.Bare}}","{{Job.Bare}}"],"alerts":["{{Alert.Bare}}"]}""",
            Text(payload)
        );
        Assert.Equal(
            (Job.Bare, Worker.Bare, Alert.Bare, (JobRef?)Job.Bare, (JobRef?)null),
            (read.Job, read.Worker, read.Alert, read.Maybe, read.None)
        );
        Assert.Null(read.Job.Ledger);
        Assert.Null(read.Worker.Ledger);
        Assert.Null(read.Alert.Ledger);
        Assert.Null(read.Maybe!.Value.Ledger);
        Assert.Equal([Job.Bare, Job.Bare], read.Jobs);
        Assert.All(read.Jobs, item => Assert.Null(item.Ledger));
        Assert.Equal([Alert.Bare], read.Alerts);
        Assert.Null(read.Alerts[0].Ledger);
    }

    [Theory]
    [InlineData("reflection")]
    [InlineData("context")]
    [InlineData("reflection-free")]
    public void A_ref_as_the_whole_payload_is_written_bare_and_reads_back_bare(string mode)
    {
        var json = Serializer(mode);

        var rtJob = RoundTrip(json, Job, $"\"{Job.Bare}\"");
        Assert.Equal(Job.Bare, rtJob);
        Assert.Null(rtJob.Ledger);
        var rtWorker = RoundTrip(json, Worker, $"\"{Worker.Bare}\"");
        Assert.Equal(Worker.Bare, rtWorker);
        Assert.Null(rtWorker.Ledger);
        var rtAlert = RoundTrip(json, Alert, $"\"{Alert.Bare}\"");
        Assert.Equal(Alert.Bare, rtAlert);
        Assert.Null(rtAlert.Ledger);
        var rtMaybe = RoundTrip<JobRef?>(json, Job, $"\"{Job.Bare}\"");
        Assert.Equal(Job.Bare, rtMaybe);
        Assert.Null(rtMaybe!.Value.Ledger);
        var rtWorkers = RoundTrip<List<WorkerRef>>(json, [Worker], $"[\"{Worker.Bare}\"]");
        Assert.Equal([Worker.Bare], rtWorkers);
        Assert.Null(rtWorkers[0].Ledger);
        var rtAlerts = RoundTrip<AlertRef[]>(json, [Alert], $"[\"{Alert.Bare}\"]");
        Assert.Equal([Alert.Bare], rtAlerts);
        Assert.Null(rtAlerts[0].Ledger);
    }

    // An address already in a stored payload reads as that address.
    [Theory]
    [InlineData("reflection")]
    [InlineData("context")]
    [InlineData("reflection-free")]
    public void A_stored_address_reads_as_that_address(string mode)
    {
        var stored = JobPayload.FromBytes(
            JobPayloadFormat.Json,
            Encoding.UTF8.GetBytes(
                $$"""{"job":"{{Job}}","worker":"{{Worker}}","alert":"{{Alert}}","maybe":"{{Job}}","none":null,"jobs":["{{Job}}","{{Job.Bare}}"],"alerts":["{{Alert}}"]}"""
            )
        );

        var read = Serializer(mode).Deserialize<Refs>(stored);

        Assert.Equal((Job, Worker, Alert, (JobRef?)Job), (read.Job, read.Worker, read.Alert, read.Maybe));
        Assert.Equal(Ledger, read.Job.Ledger);
        Assert.Equal(Ledger, read.Worker.Ledger);
        Assert.Equal(Ledger, read.Alert.Ledger);
        Assert.Equal(Ledger, read.Maybe!.Value.Ledger);
        Assert.Equal([Job, Job.Bare], read.Jobs);
        Assert.Equal(Ledger, read.Jobs[0].Ledger);
        Assert.Null(read.Jobs[1].Ledger);
        Assert.Equal([Alert], read.Alerts);
        Assert.Equal(Ledger, read.Alerts[0].Ledger);
    }

    // The attribute's converter, which the HTTP wire uses, prints the address: the payload serializer's converters win.
    [Fact]
    public void A_ref_type_s_own_converter_writes_the_address() =>
        Assert.Contains($"\"{Job}\"", JsonSerializer.Serialize(Addressed, RefsContext.Default.Refs), StringComparison.Ordinal);

    [Fact]
    public void A_ref_as_the_whole_payload_needs_no_registration_under_reflection_off()
    {
        var json = new JsonJobPayloadSerializer(ReflectionFree(app: null));

        var rtJob = RoundTrip(json, Job, $"\"{Job.Bare}\"");
        Assert.Equal(Job.Bare, rtJob);
        Assert.Null(rtJob.Ledger);
        var rtWorker = RoundTrip(json, Worker, $"\"{Worker.Bare}\"");
        Assert.Equal(Worker.Bare, rtWorker);
        Assert.Null(rtWorker.Ledger);
        var rtAlert = RoundTrip(json, Alert, $"\"{Alert.Bare}\"");
        Assert.Equal(Alert.Bare, rtAlert);
        Assert.Null(rtAlert.Ledger);
    }

    [Fact]
    public void Receipts_need_no_registration_and_replay_with_only_the_bare_ref_and_action()
    {
        var json = new JsonJobPayloadSerializer(ReflectionFree(app: null));
        var receipt = new EnqueueJobResponse(42, Job, EnqueueJobAction.Deduplicated);
        var expected = new EnqueueJobResponse(0, new JobRef(Job.Value), receipt.Action);
        var replay = json.Deserialize<EnqueueJobResponse>(json.Serialize(receipt));
        Assert.Equal(expected, replay);
        Assert.Null(replay.JobRef.Ledger);
        Assert.Equal(Text(JsonJobPayloadSerializer.Default.Serialize(receipt)), Text(json.Serialize(receipt)));
        var batch = new EnqueueJobsResponse([receipt]);
        Assert.Equal(expected, Assert.Single(json.Deserialize<EnqueueJobsResponse>(json.Serialize(batch)).Jobs));
    }

    private static JsonJobPayloadSerializer Serializer(string mode) =>
        mode switch
        {
            "reflection" => JsonJobPayloadSerializer.Default,
            "context" => JsonJobPayloadSerializer.WithResolver(RefsContext.Default),
            _ => new JsonJobPayloadSerializer(ReflectionFree(RefsContext.Default)),
        };

    // The options a reflection-off build makes: the shape every mode starts from, and the reflection-free resolver chain.
    private static JsonSerializerOptions ReflectionFree(JsonSerializerContext? app)
    {
        var options = JsonJobPayloadSerializer.Shape();
        options.TypeInfoResolver = JsonJobPayloadSerializer.ReflectionFreeResolver(app);
        options.MakeReadOnly();
        return options;
    }

    private static T RoundTrip<T>(JsonJobPayloadSerializer json, T value, string expected)
    {
        var payload = json.Serialize(value);
        Assert.Equal(expected, Text(payload));
        return json.Deserialize<T>(payload);
    }

    private static string Text(JobPayload payload) => Encoding.UTF8.GetString(payload.Data.Span);

    private sealed record Refs(
        JobRef Job,
        WorkerRef Worker,
        AlertRef Alert,
        JobRef? Maybe,
        JobRef? None,
        List<JobRef> Jobs,
        AlertRef[] Alerts
    );

    [JsonSerializable(typeof(Refs))]
    [JsonSerializable(typeof(JobRef))]
    [JsonSerializable(typeof(WorkerRef))]
    [JsonSerializable(typeof(AlertRef))]
    [JsonSerializable(typeof(JobRef?))]
    [JsonSerializable(typeof(List<WorkerRef>))]
    [JsonSerializable(typeof(AlertRef[]))]
    private sealed partial class RefsContext : JsonSerializerContext;
}
