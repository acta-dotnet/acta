# How to give Acta a JSON context for Native AOT

A source-generated `JsonSerializerContext` given to `UseJsonPayloads` serializes payloads with no runtime reflection, and `JobPayload.Json(value, typeInfo)` builds a raw payload the same way. The program runs on the JIT: it shows the registration an AOT publish needs, and the publish itself is proven by the repository's own gate.

## 1. Declare a source-generated context for the payload types

Source-generated context: covers every job input and result type so no runtime reflection is needed under Native AOT. Wired via j.UseJsonPayloads(AotPayloadContext.Default). The two options give enums the wire shape a JIT host writes (camelCase strings), so an AOT worker reads what a JIT producer enqueued.

`native-aot-json.cs` (excerpt):

```csharp
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
[JsonSerializable(typeof(ProcessOrder))]
internal sealed partial class AotPayloadContext : JsonSerializerContext;
```

## 2. Hand the context to Acta

Wire the source-generated resolver so payload (de)serialization needs no reflection.

The lines that matter:

```csharp
j.UseJsonPayloads(AotPayloadContext.Default);
```

In `native-aot-json.cs` (excerpt):

```csharp
var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddActa(j =>
{
    j.UseLocalDatabase(builder.Configuration);
    j.UseJsonPayloads(AotPayloadContext.Default);
    j.AddWorker<NativeAotJsonJobs>();
});

using var host = builder.Build();
await host.StartAsync();
```

## 3. Build a raw payload with its type info

JobPayload.Json(value, typeInfo) is the AOT-safe path: the JsonTypeInfo comes from the source-generated context so no runtime reflection touches the payload type. The program enqueues `process-order` with it, which prints the order.

The lines that matter:

```csharp
var payload = JobPayload.Json(new ProcessOrder("ORD-001", 3), AotPayloadContext.Default.ProcessOrder);
```

In `native-aot-json.cs` (excerpt):

```csharp
var jobs = host.Services.GetRequiredService<IJobs>();

Console.WriteLine("Enqueuing with source-generated type info (no reflection)...");

var payload = JobPayload.Json(new ProcessOrder("ORD-001", 3), AotPayloadContext.Default.ProcessOrder);
var request = JobRequestBuilder.Create("native-aot-json", "process-order").Payload(payload).Build();

var enqueued = await jobs.EnqueueAsync(request, CancellationToken.None);
Console.WriteLine($"Enqueued {enqueued.JobRef} ({enqueued.Action})");

(await jobs.WaitAsync(enqueued)).ThrowIfFailed();
```

## 4. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/900-runtime-and-tuning/901-native-aot-json
```

Its output must contain:

```text
Processed order ORD-001 x3
Status: Succeeded
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- A host that starts without reflection checks every job's JSON input and result type and refuses to start, naming each one the context lacks. Set `UseStringEnumConverter = true` and camelCase naming on the context, the form a JIT host writes.
- The name in `[Job("process-order")]` and the namespace in `[assembly: JobNamespace("native-aot-json")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `ProcessOrder` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `process-order-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](/learn/502-job-versions.md).

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/900-runtime-and-tuning/901-native-aot-json/native-aot-json.cs)

Verified with every Acta release

`UseLocalDatabase` is a helper of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to set how many jobs a worker runs at once](/learn/904-worker-tuning.md)
