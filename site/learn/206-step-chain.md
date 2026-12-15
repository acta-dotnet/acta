# How to feed one step's result into the next

A step can return a value. Each result is recorded once, so the next step takes it as its input and a replay rebuilds the chain from the records.

## 1. Return a value from a step

Typed durable steps: each result is recorded once, so on replay the chain rebuilds from recorded outputs and no step re-runs. A body that returns null fails the job for good, since a retry would run the finished body again. A result over `Advanced.MaxInlinePayloadBytes` is stored with a warning, up to 16 MiB.

`step-chain.cs` (excerpt):

```csharp
var fetched = await ctx.RunStepAsync("fetch", async step =>
{
    await Task.Delay(50, ct);
    Console.WriteLine($"[{doc.DocId}] fetched");
    return new FetchedDocument(doc.DocId, 4096);
});
```

## 2. Use it in the next step

`fetched` is the value the first step returned. On a retry it comes from that step's record, so this step reads the same bytes whether `fetch` ran just now or an execution ago.

`step-chain.cs` (excerpt):

```csharp
var extracted = await ctx.RunStepAsync("extract-text", async step =>
{
    await Task.Delay(50, ct);
    Console.WriteLine($"[{doc.DocId}] extracted text from {fetched.Bytes} bytes");
    return new ExtractedText(doc.DocId, 600);
});
```

## 3. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/200-durable-execution/206-step-chain
```

Its output must contain:

```text
[guide.pdf] done -> 4096 bytes, 600 words, summary "600-word digest"
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- `"fetch"`, `"extract-text"` and `"summarize"` are the keys to each step's stored result. Rename one and it runs again for every document that already ran it.
- A step's stored result must stay readable by the new code: `FetchedDocument` is what `"fetch"` wrote for the jobs already stored.
- The name in `[Job("index-document")]` and the namespace in `[assembly: JobNamespace("step-chain")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `IndexDocument` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `index-document-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](/learn/502-job-versions.md).

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/200-durable-execution/206-step-chain/step-chain.cs)

Verified with every Acta release

`UseLocalDatabase` is a helper of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to check, delete, and default a job's variables](/learn/216-variable-lifecycle.md)
