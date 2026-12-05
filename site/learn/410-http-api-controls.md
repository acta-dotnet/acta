# How to control jobs over HTTP

`MapActaApi` mounts the operator API without the dashboard. Its controls are off until `EnableControls` is set, answer local requests only by default, and a control request has to confirm itself.

## 1. Mount the API and turn the controls on

Every route that changes a job is off until the host sets `EnableControls`.

The lines that matter:

```csharp
options.EnableControls = true;
```

In `http-api-controls.cs` (excerpt):

```csharp
app.MapActaApi("/acta/api", options =>
{
    options.EnableControls = true;

    // LocalOnly stays true (the default). The TestServer client is treated as local. To serve remote callers, set
    // LocalOnly = false together with RequirePermissions and the policies it names, as 413 does. A bare
    // RequireAuthorization would let every signed-in user do everything.
});
```

## 2. Confirm the control request

A control passes with the `X-Acta-Control: true` header, a JSON content type, or a Bearer authorization header. A form post from another site can send none of the three. The same POST without the header is refused with 400; the program sends that one first.

The lines that matter:

```csharp
var withHeader = new HttpRequestMessage(HttpMethod.Post, pauseUrl);
withHeader.Headers.Add("X-Acta-Control", "true");
var appliedResponse = await client.SendAsync(withHeader);
```

In `http-api-controls.cs` (excerpt):

```csharp
// With X-Acta-Control: true the bodyless call is confirmed and the verb is applied.
Console.WriteLine();
Console.WriteLine("POST pause WITH X-Acta-Control: true:");

var withHeader = new HttpRequestMessage(HttpMethod.Post, pauseUrl);
withHeader.Headers.Add("X-Acta-Control", "true");
var appliedResponse = await client.SendAsync(withHeader);
Console.WriteLine($"  -> {(int)appliedResponse.StatusCode} {appliedResponse.StatusCode}");

var snapshot = await jobs.GetAsync(jobRef);
Console.WriteLine($"  job status after pause: {snapshot!.Status}");
```

## 3. The job it acts on

`http-api-controls.cs` (excerpt):

```csharp
public static class SampleTaskJob
{
    [Job("sample-task")]
    public static async Task Handle(SampleTask input, CancellationToken ct)
    {
        await Task.Delay(TimeSpan.FromSeconds(30), ct);
    }
}
```

## 4. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/400-observability-and-alerts/410-http-api-controls
```

Its output must contain:

```text
  -> 400 BadRequest
  -> 200 OK
job status after pause: Paused
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- While `EnableControls` is off, every route that writes answers 403 and names the setting. A control request confirms itself with the header `X-Acta-Control: true`, a JSON content type, or a `Bearer` authorization header.
- The name in `[Job("sample-task")]` and the namespace in `[assembly: JobNamespace("http-api-controls")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `SampleTask` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `sample-task-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](/learn/502-job-versions.md).

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/400-observability-and-alerts/410-http-api-controls/http-api-controls.cs)

Verified with every Acta release

`UseLocalDatabase` is a helper of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to require permissions on the HTTP API](/learn/413-http-api-authorization.md)
