# How to require permissions on the HTTP API

`RequirePermissions` has every route of the HTTP API check the host's policy named for its permission: read, enqueue, control, or admin. A caller with no credential gets 401, and one that lacks the permission gets 403 naming it.

## 1. Add one policy per permission

One policy per permission, each requiring a claim. Mapping throws when one of the four is missing.

The lines that matter:

```csharp
builder.Services.AddAuthorization(options =>
{
    options.AddPolicy(ActaPermissions.Read, policy => policy.RequireClaim(PermissionHeaderHandler.ClaimType, ActaPermissions.Read));
    options.AddPolicy(ActaPermissions.Enqueue, policy => policy.RequireClaim(PermissionHeaderHandler.ClaimType, ActaPermissions.Enqueue));
    options.AddPolicy(ActaPermissions.Control, policy => policy.RequireClaim(PermissionHeaderHandler.ClaimType, ActaPermissions.Control));
    options.AddPolicy(ActaPermissions.Admin, policy => policy.RequireClaim(PermissionHeaderHandler.ClaimType, ActaPermissions.Admin));
});
```

In `http-api-authorization.cs` (excerpt):

```csharp
// The host owns authentication: Acta ships none. This header scheme stands in for the host's own (cookies, JWT bearer
// tokens, Windows) and believes the permission a caller names, which only a demo may do.
builder
    .Services.AddAuthentication(PermissionHeaderHandler.SchemeName)
    .AddScheme<AuthenticationSchemeOptions, PermissionHeaderHandler>(PermissionHeaderHandler.SchemeName, null);

builder.Services.AddAuthorization(options =>
{
    options.AddPolicy(ActaPermissions.Read, policy => policy.RequireClaim(PermissionHeaderHandler.ClaimType, ActaPermissions.Read));
    options.AddPolicy(ActaPermissions.Enqueue, policy => policy.RequireClaim(PermissionHeaderHandler.ClaimType, ActaPermissions.Enqueue));
    options.AddPolicy(ActaPermissions.Control, policy => policy.RequireClaim(PermissionHeaderHandler.ClaimType, ActaPermissions.Control));
    options.AddPolicy(ActaPermissions.Admin, policy => policy.RequireClaim(PermissionHeaderHandler.ClaimType, ActaPermissions.Admin));
});

// UseTestServer skips binding to a real port: the HttpClient talks in-process.
builder.WebHost.UseTestServer();

var app = builder.Build();
```

## 2. Require the permissions on the API

Every route, reads included, is then authorized against the policy named for the permission it declares.

The lines that matter:

```csharp
app.MapActaApi("/acta/api", options =>
{
    options.EnableControls = true;
    options.RequirePermissions = true;
});
```

In `http-api-authorization.cs` (excerpt):

```csharp
app.MapActaApi("/acta/api", options =>
{
    options.EnableControls = true;
    options.RequirePermissions = true;
});

await app.StartAsync();

var jobs = app.Services.GetRequiredService<IJobs>();
var client = app.GetTestClient();
const string jobNamespace = "http-api-authorization";
```

## 3. The job it acts on

`http-api-authorization.cs` (excerpt):

```csharp
public static class SampleTaskJob
{
    [Job("sample-task")]
    public static void Handle(SampleTask input) { }
}
```

## 4. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/400-observability-and-alerts/413-http-api-authorization
```

Its output must contain:

```text
GET /acta/api/v1/jobs -> 401 Unauthorized
GET /acta/api/v1/jobs -> 200 OK
/pause -> 403 Forbidden: This operation needs the acta.control permission.
POST /acta/api/v1/jobs -> 201 Created
/pause -> 200 OK
/suspend -> 403 Forbidden: This operation needs the acta.admin permission.
/suspend -> 200 OK
/resume -> 200 OK
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- Each route carries its permission, and the OpenAPI document names it in `x-acta-permission`. Reads need `acta.read` once `RequirePermissions` is on.
- The name in `[Job("sample-task")]` and the namespace in `[assembly: JobNamespace("http-api-authorization")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `SampleTask` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `sample-task-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](/learn/502-job-versions.md).

## Notes on the program

`RequirePermissions = true` makes Acta authorize every route of its HTTP API, reads included, against the
host's policy named for the route's permission: `acta.read`, `acta.enqueue`, `acta.control`, or
`acta.admin`, the constants of `ActaPermissions`. The host defines the four policies with
`AddAuthorization`, each requiring a claim here. The host also owns authentication, and Acta ships none, so
the program defines a header scheme of its own that believes the permission a caller names, which only a
demo may do.

The run calls the API in-process as callers holding one permission each and prints what the server
answered:

- With no credential, `GET /acta/api/v1/jobs` answers 401.
- `acta.read` reads the jobs list (200) and is refused pausing a job (403, whose detail names `acta.control`).
- `acta.enqueue` enqueues a job (201) and is refused pausing it (403).
- `acta.control` pauses it (200) and is refused suspending the namespace (403, naming `acta.admin`).
- `acta.admin` suspends and resumes the namespace (200).

Each operation names the permission it needs as `x-acta-permission` in the [OpenAPI document](https://github.com/acta-dotnet/acta/blob/main/docs/reference/openapi.json).

### Run the experiment

```bash
dotnet run --project learn/400-observability-and-alerts/413-http-api-authorization
```

It runs on the local SQLite database, like every how-to, and exits when the calls are done.

### Break it

Delete the `acta.admin` policy and run again: mapping throws, naming the missing policy, before the host
serves a request. Put it back and add `options.ConfigureEndpoints = group => group.AllowAnonymous();` to the
mapping: every call answers as before, because Acta evaluates the policies in its own endpoint filter, which
an `AllowAnonymous` on the routes does not switch off.

### Source trail

- [`http-api-authorization.cs`](https://github.com/acta-dotnet/acta/blob/main/learn/400-observability-and-alerts/413-http-api-authorization/http-api-authorization.cs)
- [Permissions in the operator guide](https://github.com/acta-dotnet/acta/blob/main/docs/operator-guide.md#permissions)
- [`PermissionFilter.cs`](https://github.com/acta-dotnet/acta/blob/main/src/Acta.AspNetCore/Http/PermissionFilter.cs)
- [`PermissionTests.cs`](https://github.com/acta-dotnet/acta/blob/main/tests/Acta.Tests/AspNetCore/PermissionTests.cs)

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/400-observability-and-alerts/413-http-api-authorization/http-api-authorization.cs)

Verified with every Acta release

`UseLocalDatabase` is a helper of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to put the dashboard behind your sign-in](/learn/414-dashboard-sign-in.md)
