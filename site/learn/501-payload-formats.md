# How to store a job's payload in a custom format

A job names the format its payload is stored in: JSON by default, or a format of your own. This program adds two custom formats, `scalar-v1` and `json-gzip`, and runs the same echo job through each.

## 1. Give each format a name and an id

The name is what a job writes in its attribute, so it is a constant. The id is stored with every payload: pick one from 128 to 255 and never change it. The ids below 128 are Acta's own.

The lines that matter:

```csharp
public const string ScalarV1 = "scalar-v1";
public const string JsonGzip = "json-gzip";

public static readonly JobPayloadFormat ScalarV1Format = JobPayloadFormat.Custom(128, ScalarV1);
public static readonly JobPayloadFormat JsonGzipFormat = JobPayloadFormat.Custom(130, JsonGzip);
```

In `PayloadFormats.cs` (excerpt):

```csharp
/// <summary>
/// Format names and ids for the two custom serializers. The kebab-case names are <c>const string</c>
/// because <c>[Job(Format = ...)]</c> needs a compile-time constant, and hand-written because the
/// source generator reads them as ordinary source while building descriptors.
/// </summary>
public static class PayloadFormats
{
    public const string ScalarV1 = "scalar-v1";
    public const string JsonGzip = "json-gzip";

    public static readonly JobPayloadFormat ScalarV1Format = JobPayloadFormat.Custom(128, ScalarV1);
    public static readonly JobPayloadFormat JsonGzipFormat = JobPayloadFormat.Custom(130, JsonGzip);
}
```

## 2. Write the serializer for a format

A serializer says which format it is, and turns a value into the bytes Acta stores and those bytes back into the value. The attribute declares the format's id and name to the build, which checks that no two serializers claim the same. This one writes JSON and compresses it.

`Serializers/JsonGzipSerializer.cs` (excerpt):

```csharp
[JobPayloadFormatDeclaration(130, "json-gzip")]
public sealed class JsonGzipSerializer : IJobPayloadSerializer
{
    private static readonly JsonSerializerOptions DefaultJson = new(JsonSerializerDefaults.Web);

    private readonly JsonSerializerOptions _json;

    public JsonGzipSerializer()
        : this(DefaultJson) { }

    public JsonGzipSerializer(JsonSerializerOptions json)
    {
        _json = json;
    }

    public JobPayloadFormat Format => PayloadFormats.JsonGzipFormat;

    public JobPayload Serialize<T>(T value)
    {
        var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(value, _json);

        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true))
        {
            gzip.Write(jsonBytes);
        }
        return JobPayload.FromBytes(Format, output.ToArray());
    }

    public T Deserialize<T>(JobPayload payload)
    {
        if (payload.Format.Id != Format.Id)
        {
            throw new InvalidOperationException($"Expected payload format {Format}, got {payload.Format}.");
        }

        if (!MemoryMarshal.TryGetArray(payload.Data, out var segment) || segment.Array is null)
        {
            throw new InvalidOperationException("json-gzip expects array-backed payload memory.");
        }

        using var input = new MemoryStream(segment.Array, segment.Offset, segment.Count, writable: false, publiclyVisible: false);
        using var gzip = new GZipStream(input, CompressionMode.Decompress);

        return JsonSerializer.Deserialize<T>(gzip, _json) ?? throw new JsonException($"Could not deserialize {typeof(T).FullName}.");
    }
}
```

## 3. Register a serializer for each format

A custom format is an `IJobPayloadSerializer` the app adds beside Acta's own.

The lines that matter:

```csharp
j.AddPayloadSerializer<ScalarV1Serializer>();
j.AddPayloadSerializer<JsonGzipSerializer>();
```

In `Program.cs` (excerpt):

```csharp
[assembly: JobNamespace("payload-formats")]

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddSingleton(new LearnLab(builder.Configuration, args));

builder.Services.UseActa(j =>
{
    j.UseLocalDatabase(builder.Configuration);

    j.AddPayloadSerializer<ScalarV1Serializer>();
    j.AddPayloadSerializer<JsonGzipSerializer>();
    j.AddWorker<PayloadFormatsJobs>();
});
builder.Services.AddHostedService<Primer>();

await builder.Build().RunAsync();
```

## 4. Name the format on the job

The lines that matter:

```csharp
[Job("echo-gzip", Format = PayloadFormats.JsonGzip)]
```

In `EchoGzip.cs` (excerpt):

```csharp
public sealed class EchoGzipHandler
{
    public const int TargetCount = 250;
    private static long _count;

    [Job("echo-gzip", Format = PayloadFormats.JsonGzip)]
    public Task<EchoGzip> Handle(EchoGzip input, CancellationToken ct)
    {
        var n = Interlocked.Increment(ref _count);
        if (n == TargetCount)
        {
            Console.WriteLine($"  json-gzip   echo-gzip      [{n}/{TargetCount}]");
        }
        return Task.FromResult(input);
    }
}
```

## 5. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/500-payloads/501-payload-formats
```

Its output must contain:

```text
echo-json      [250/250]
echo-scalar    [250/250]
echo-gzip      [250/250]
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- The names in `[Job("echo-scalar")]`, `[Job("echo-gzip")]` and `[Job("echo-json")]`, and the namespace in `[assembly: JobNamespace("payload-formats")]`, are stored with every job. Treat them as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `EchoGzip` is stored with each job as its input and as its result. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `echo-gzip-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](/learn/502-job-versions.md).

## Check yourself

1. Jobs are stored in one payload format and you change the handler to another. What do the stored jobs need?
   - a) Nothing, the format is read from the new code
   - b) A new versioned job name, with the old handler kept until its jobs have finished
   - c) A change to the database
   - Answer: b. The format is stored with each job, so a handler that reads another format is another job.

## The lab behind it: payload format is a durable contract choice

This program is an Engineering Lab: beside the how-to it prints the rows that show what happened, and its notes weigh the design against the alternatives.

### The problem

One mandatory JSON representation is convenient, but it can waste bytes and CPU for dense or tiny
payloads. Choosing only the smallest encoding, however, can make operations and contract evolution much
harder.

### Common approaches

| Format | Strength | Cost |
| --- | --- | --- |
| JSON | Inspectable, interoperable, easy to evolve | Larger and often slower |
| Binary codec (MessagePack, protobuf) | Compact and fast | A package to depend on, and less SQL/operator readability |
| Gzip JSON | Preserves the JSON model with fewer bytes | CPU cost and no direct readability |
| Custom scalar | Minimal representation | Tight contract and migration burden |

### Why this design

Acta makes the codec name/identifier part of the durable job definition. Custom serializers are
registered explicitly and source-validated. The runtime can therefore round-trip several formats
without pretending that opaque bytes have no contract.

### Trade-offs

Every long-lived format needs compatibility, deployment-order, and migration discipline. Compact custom
formats reduce operator readability, and compression may cost more CPU than the saved storage is worth.

### Run the experiment

```bash
dotnet run --project learn/500-payloads/501-payload-formats
```

The program runs a built-in JSON baseline plus two custom formats, gzip JSON and a custom scalar, times
serialization separately from the batch-enqueue round trip, waits for completion, and executes the printed
byte-size comparison. Both custom serializers are plain .NET with no package: a binary codec plugs into the
same `IJobPayloadSerializer` seam. Every run gets a fresh correlation key, so completion waits and
measurements exclude historical rows.

### Rows to inspect

Run with `--all-columns` to execute the visible `SELECT *` Explore query first. The default Notice
queries select the fields that prove the lesson, and the text below explains their meaning.

`jobs_view` shows the durable format and whether input is human-readable. The second query deliberately
descends to `jobs`/`jobs_state` to measure physical bytes; `{{bytes:...}}` and `{{schema}}` are expanded by
the lab for SQLite, PostgreSQL, or SQL Server. Base tables are internal, not an application query API.

### Break it

Remove one serializer registration and observe startup/contract failure rather than silent decoding with
the wrong codec. Change the payload shape without a compatibility plan and consider how old rows decode.

### When not to use

Stay with JSON when volume is modest, inspection matters, or ecosystem interoperability dominates. Use
blob/object references rather than any inline codec for genuinely large payloads. Benchmark realistic
data before choosing compression.

### Source trail

- [The related Engineering Lab](https://github.com/acta-dotnet/acta/blob/main/docs/engineering-labs.md)
- [`Primer.cs`](https://github.com/acta-dotnet/acta/blob/main/learn/500-payloads/501-payload-formats/Primer.cs)
- [`ScalarV1Serializer.cs`](https://github.com/acta-dotnet/acta/blob/main/learn/500-payloads/501-payload-formats/Serializers/ScalarV1Serializer.cs)
- [`JobPayloadSerializerRegistry.cs`](https://github.com/acta-dotnet/acta/blob/main/src/Acta/Payloads/JobPayloadSerializerRegistry.cs)
- [`ActaManifestGenerator.cs`](https://github.com/acta-dotnet/acta/blob/main/src/Acta.Generators/Jobs/ActaManifestGenerator.cs)

[View complete source on GitHub](https://github.com/acta-dotnet/acta/tree/main/learn/500-payloads/501-payload-formats)

Verified with every Acta release

`UseLocalDatabase` and `LearnLab` are helpers of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to run a job on a repeating schedule](/learn/101-recurring-job.md)
