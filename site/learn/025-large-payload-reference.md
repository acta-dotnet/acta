# How to pass a large file by reference

Keep a big file in blob storage and enqueue a reference to it, with its checksum and size, instead of the bytes.

## 1. Make the input a reference to the file

Avoid passing the file bytes directly; large byte-array inputs exceed the inline payload limit. Use a stable reference with URI, checksum, size, and content type for the handler to verify.

`large-payload-reference.cs` (excerpt):

```csharp
public sealed record ProcessExport(string BlobUri, string Sha256, long SizeBytes, string ContentType);
```

## 2. Enqueue the reference

The input is the durable pointer plus verification contract, not the file itself.

The lines that matter:

```csharp
var outcome = await jobs.EnqueueAsync(
    new ProcessExport(BlobUri: new Uri(exportPath).AbsoluteUri, Sha256: sha256, SizeBytes: bytes.LongLength, ContentType: "text/csv")
);
```

In `large-payload-reference.cs` (excerpt):

```csharp
var bytes = await File.ReadAllBytesAsync(exportPath);
var sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));

var outcome = await jobs.EnqueueAsync(
    new ProcessExport(BlobUri: new Uri(exportPath).AbsoluteUri, Sha256: sha256, SizeBytes: bytes.LongLength, ContentType: "text/csv")
);

Console.WriteLine($"Job {outcome.JobRef} enqueued with a reference to a {bytes.LongLength}-byte file (not the bytes).");
Console.WriteLine("Worker is running - press Ctrl+C to stop.");

await host.WaitForShutdownAsync();
await host.StopAsync();
```

## 3. Verify the file in the handler before you trust it

Verify size and checksum before trusting the content.

The lines that matter:

```csharp
var sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
if (bytes.LongLength != input.SizeBytes || sha256 != input.Sha256)
{
    // A plain throw is retried under the job's budget. To fail a mismatch for good, take a `JobContext` and
    // call `ctx.FailAsync`.
    throw new InvalidOperationException($"Reference {input.BlobUri} failed size/checksum verification.");
}
```

In `large-payload-reference.cs` (excerpt):

```csharp
[Job("process-export")]
public static async Task<string> Handle(ProcessExport input, CancellationToken ct)
{
    var path = new Uri(input.BlobUri).LocalPath;
    var bytes = await File.ReadAllBytesAsync(path, ct);

    var sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
    if (bytes.LongLength != input.SizeBytes || sha256 != input.Sha256)
    {
        // A plain throw is retried under the job's budget. To fail a mismatch for good, take a `JobContext` and
        // call `ctx.FailAsync`.
        throw new InvalidOperationException($"Reference {input.BlobUri} failed size/checksum verification.");
    }

    var rows = bytes.Length == 0 ? 0 : Encoding.UTF8.GetString(bytes).Split('\n', StringSplitOptions.RemoveEmptyEntries).Length - 1;

    var result = $"processed {input.BlobUri}: {rows} rows, {input.SizeBytes} bytes ({input.ContentType})";
    Console.WriteLine(result);
    return result;
}
```

## 4. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/000-fundamentals/025-large-payload-reference
```

Its output must contain:

```text
enqueued with a reference to a 21-byte file (not the bytes).
: 2 rows, 21 bytes (text/csv)
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- The job's input is the pointer to the file and the means to verify it, not the file. The handler opens the file, verifies it, processes it, and returns a small result.
- The name in `[Job("process-export")]` and the namespace in `[assembly: JobNamespace("large-payload-reference")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `ProcessExport` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `process-export-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](/learn/502-job-versions.md).

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/000-fundamentals/025-large-payload-reference/large-payload-reference.cs)

Verified with every Acta release

`UseLocalDatabase` is a helper of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to store a job's payload in a custom format](/learn/501-payload-formats.md)
