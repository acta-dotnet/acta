# How to see your jobs in the dashboard

`MapActa` serves the dashboard and its JSON API from your own app. Its controls are off until you turn them on.

## 1. Map the dashboard into your app

`MapActa` adds the dashboard and its JSON API under the path you give. By default it answers local requests only, and its controls (pause, resume, cancel, restart) stay disabled until `EnableControls` is set.

The lines that matter:

```csharp
var enableControls = builder.Configuration.GetValue<bool>("Acta:Dashboard:EnableControls");
app.MapActa("/acta", options => options.EnableControls = enableControls);
```

In `Program.cs` (excerpt):

```csharp
// The failed/retrying rows are intentional fixtures; preserve their evidence without startup stack-trace noise.
builder.Logging.AddFilter("Acta", LogLevel.Error);

var app = builder.Build();

var enableControls = builder.Configuration.GetValue<bool>("Acta:Dashboard:EnableControls");
app.MapActa("/acta", options => options.EnableControls = enableControls);

await app.StartAsync();
```

## 2. The job it acts on

`Program.cs` (excerpt):

```csharp
public static class GreetVisitorJob
{
    [Job("greet-visitor")]
    public static async Task<string> Handle(GreetVisitor input, CancellationToken ct)
    {
        await Task.Delay(200, ct);
        return $"Hello, {input.Name}!";
    }
}
```

## 3. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/000-fundamentals/022-dashboard
```

Its output must contain:

```text
[invoice-42] waiting for approval
Seeded success, failure, retry, signal, recurring, parent, and child states for inspection.
Dashboard: http://127.0.0.1:
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- `"approval"` names the signal a job waits on, and the dashboard raises it by that name. A renamed signal is a different signal, so let the waiting jobs finish before you rename it.
- `"thumbnail"` is how a parent that runs again finds the child it already started. A renamed child is new work.
- The name in each `[Job(...)]`, such as `[Job("greet-visitor")]`, and the namespace in `[assembly: JobNamespace("dashboard-sample")]`, are stored with every job. Treat them as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `GreetVisitor` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `greet-visitor-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](/learn/502-job-versions.md).

## The lab behind it: an embedded dashboard with a safe default

This program is an Engineering Lab: beside the how-to it prints the rows that show what happened, and its notes weigh the design against the alternatives.

### The problem

A useful job UI needs representative runtime states, but mapping mutation endpoints casually can turn an
observability feature into an unaudited production control surface.

### Common approaches

- Deploy a separate dashboard/control service.
- Embed a read-only UI beside the application.
- Enable controls explicitly and protect them with operator authorization.
- Build a domain-specific operator API and UI.

### Why this design

`MapActa` ships the API and dashboard assets with the app that owns the jobs. This lab seeds success,
failure, retry, signal-waiting, recurring, parent, and child states. Controls remain disabled unless the
configuration switch is intentionally set. Expected handler warnings are suppressed in the console so
the startup URL remains obvious; their durable failures and full event evidence remain in Acta.

### Trade-offs

Embedding ties dashboard lifecycle and resource use to the host. It is not a substitute for centralized
authentication, authorization, network policy, or fleet-wide aggregation. Enabling controls expands the
application's operational attack surface.

### Run the experiment

```bash
dotnet run --project learn/000-fundamentals/022-dashboard
```

Then opt in locally and compare:

```bash
Acta__Dashboard__EnableControls=true dotnet run --project learn/000-fundamentals/022-dashboard
```

In PowerShell, set `$env:Acta__Dashboard__EnableControls='true'` first.

### Rows to inspect

Run with `--all-columns` to execute the visible `SELECT *` Explore query first. The default Notice
queries select the fields that prove the lesson, and the text below explains their meaning.

The startup query shows the same `jobs_view` states rendered by the UI. Explore events, schedules,
workers, alerts, lineage, and explanations in the dashboard. These curated surfaces are for operations;
the internal storage tables are not a public compatibility contract.

### Break it

Try a mutation while controls are disabled, then opt in and repeat it confirmed, with the header
`X-Acta-Control: true`, a JSON content type, or a Bearer authorization header, or through the UI
flow; a body member the endpoint does not take answers 400.
The surface is local-only: a request must come from loopback and name the host as `localhost` or an IP
address, so browse to `localhost`, not the machine name. Binding beyond localhost exposes nothing by
itself; serving remote callers takes `LocalOnly = false` plus `RequirePermissions` and the host's policies for
it: [Put the dashboard behind your sign-in](/learn/414-dashboard-sign-in.md).

### When not to use

Use a centralized operations product when one UI must span many deployments, databases, or trust zones.
Build a custom UI when operators need domain-specific workflows rather than generic job controls.

### Source trail

- [The controls Engineering Lab](https://github.com/acta-dotnet/acta/blob/main/docs/engineering-labs.md)
- [The embedded-dashboard Engineering Lab](https://github.com/acta-dotnet/acta/blob/main/docs/engineering-labs.md)
- [`Program.cs`](https://github.com/acta-dotnet/acta/blob/main/learn/000-fundamentals/022-dashboard/Program.cs)
- [`ActaEndpointOptions.cs`](https://github.com/acta-dotnet/acta/blob/main/src/Acta.AspNetCore/Configuration/ActaEndpointOptions.cs)
- [`JobsEndpoints.cs`](https://github.com/acta-dotnet/acta/blob/main/src/Acta.AspNetCore/Operations/Jobs/JobsEndpoints.cs)

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/000-fundamentals/022-dashboard/Program.cs)

Verified with every Acta release

`UseLocalDatabase` and `LearnLab` are helpers of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to show where each job is on your own page](/learn/415-own-status-page.md)
