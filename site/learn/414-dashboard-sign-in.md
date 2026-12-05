# How to put the dashboard behind your sign-in

The dashboard and its API sit behind the host's own sign-in. The host maps its roles to Acta's four permissions; with no session a page goes to the sign-in, and an API call answers 401.

## 1. Use the host's own sign-in

Acta ships no sign-in: the host owns it. This is ASP.NET Core's cookie handler with no Identity behind it, and `LoginPath` is the page a dashboard reader with no session is sent to. The ticket is short and never renewed, so a session ends while the dashboard is open; a real host chooses its own lifetime.

The lines that matter:

```csharp
builder
    .Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(cookie =>
    {
        cookie.LoginPath = "/sign-in";
        cookie.ExpireTimeSpan = TimeSpan.FromMinutes(2);
        cookie.SlidingExpiration = false;
    });
```

In `dashboard-sign-in.cs` (excerpt):

```csharp
builder.Services.UseActa(j =>
{
    j.UseLocalDatabase(builder.Configuration);
    j.AddWorker<DashboardSignInJobs>();
});

builder
    .Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(cookie =>
    {
        cookie.LoginPath = "/sign-in";
        cookie.ExpireTimeSpan = TimeSpan.FromMinutes(2);
        cookie.SlidingExpiration = false;
    });
```

## 2. Map your roles to the four permissions

The roles are the host's own. Acta asks for one policy per permission, and mapping throws when one of the four is missing.

The lines that matter:

```csharp
builder.Services.AddAuthorization(options =>
{
    options.AddPolicy(ActaPermissions.Read, policy => policy.RequireRole("Reader", "Operator", "Admin"));
    options.AddPolicy(ActaPermissions.Enqueue, policy => policy.RequireRole("Operator", "Admin"));
    options.AddPolicy(ActaPermissions.Control, policy => policy.RequireRole("Operator", "Admin"));
    options.AddPolicy(ActaPermissions.Admin, policy => policy.RequireRole("Admin"));
});
```

In `dashboard-sign-in.cs` (excerpt):

```csharp
builder.Services.AddAuthorization(options =>
{
    options.AddPolicy(ActaPermissions.Read, policy => policy.RequireRole("Reader", "Operator", "Admin"));
    options.AddPolicy(ActaPermissions.Enqueue, policy => policy.RequireRole("Operator", "Admin"));
    options.AddPolicy(ActaPermissions.Control, policy => policy.RequireRole("Operator", "Admin"));
    options.AddPolicy(ActaPermissions.Admin, policy => policy.RequireRole("Admin"));
});
builder.Services.AddAntiforgery();

var app = builder.Build();
app.UseAuthentication();
app.UseAuthorization();
app.UseAntiforgery();
```

## 3. Require the permissions on the dashboard

RequirePermissions has Acta check every route, the dashboard's pages included, against the policy named for its permission. With no session a page is sent to the host's own sign-in, and an API call answers 401 with no redirect, which the dashboard shows as an ended session. LocalOnly and the control confirmation stay on.

The lines that matter:

```csharp
app.MapActa("/acta", options =>
{
    options.EnableControls = true;
    options.RequirePermissions = true;
```

In `dashboard-sign-in.cs` (excerpt):

```csharp
app.MapActa("/acta", options =>
{
    options.EnableControls = true;
    options.RequirePermissions = true;
});

await app.StartAsync();
```

## 4. The job it acts on

`dashboard-sign-in.cs` (excerpt):

```csharp
public static class SampleTaskJob
{
    [Job("sample-task")]
    public static void Handle(SampleTask input) { }
}
```

## 5. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/400-observability-and-alerts/414-dashboard-sign-in
```

Its output must contain:

```text
GET /acta/ -> 302 http://
/sign-in?ReturnUrl=%2Facta%2F
GET /acta/api/v1/jobs -> 401
POST /sign-in -> 400
POST /sign-in -> 302 /acta/
holds acta.read
/pause -> 403 This operation needs the acta.control permission.
the job is Ready
/pause -> 200 applied
the job is Paused
/suspend -> 403 This operation needs the acta.admin permission.
/suspend -> 200 applied
the namespace is Suspended
/resume -> 200 applied
the namespace is Active
POST /sign-out -> 302 /sign-in
GET /acta/api/v1/capabilities -> 401
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- A call with no session is challenged by the host's scheme: an API route answers 401 and never a redirect, and a dashboard page answers as the scheme does, so a cookie scheme sends a browser to sign in.
- The name in `[Job("sample-task")]` is stored with every job. Treat it as permanent once jobs exist under it: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `SampleTask` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `sample-task-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](/learn/502-job-versions.md).

## Notes on the program

The dashboard and the API behind the host's own sign-in. Acta ships no authentication: the host signs people in
its own way and tells Acta what each may do through four policies, `acta.read`, `acta.enqueue`, `acta.control`
and `acta.admin`, the constants of `ActaPermissions`. Here the host uses ASP.NET Core's cookie handler with no
Identity behind it and three development-only users, and its roles sit behind the policies:

| Role | `acta.read` | `acta.enqueue` | `acta.control` | `acta.admin` |
|---|---|---|---|---|
| Reader | yes | | | |
| Operator | yes | yes | yes | |
| Admin | yes | yes | yes | yes |

The roles are the host's. Acta reads the policies and has no users or roles of its own.

`RequirePermissions = true` is what makes the pair work in a browser. With no session a dashboard page is sent
to the sign-in page, and an API call answers 401 with no redirect, which the dashboard shows as an ended session.

On start the program signs in as each user through the real form and prints what the server answered:

- Nobody signed in: the dashboard redirects to `/sign-in`, the API answers 401, and a sign-in post without its
  antiforgery token answers 400.
- Reader reads the jobs list (200), holds `acta.read` alone, and is refused a pause sent by hand (403, naming
  `acta.control`); the job stays as it was.
- Operator pauses the job (200 `applied`, and the job reads back Paused) and is refused suspending the namespace
  (403, naming `acta.admin`).
- Admin suspends and resumes the namespace (200 `applied` each, read back).
- After sign-out the API answers 401 again.

A 200 alone would not show a change, since a control that finds nothing to do also answers 200, with
`already-in-state`: the run prints each answer's action and reads the state back.

### Run the experiment

```bash
dotnet run --project learn/400-observability-and-alerts/414-dashboard-sign-in
```

Then open the address it prints and sign in as `reader`, `operator` or `admin`; each one's password is its name.

- As reader the dashboard is marked read-only and shows no controls. As operator the paused job can be resumed.
- A session lasts two minutes and is never renewed. Leave the dashboard open: it says the session has ended, and
  a reload goes through the sign-in page and comes back.
- Sign out, or change user, at `/sign-in`.

### What a real host changes

- The users: its own store and password check, or an external provider. The role comes from the host, never
  from the request.
- The session: its own lifetime. Signing out clears the browser's cookie; a copy of the cookie still answers
  until its ticket ends, so keep tickets short or keep sessions on the server.
- Reach: `LocalOnly` stays on here. Off the local machine, set it to false, serve HTTPS only with
  `CookieSecurePolicy.Always`, and set `AllowedHosts`.
- What stays: the antiforgery token on both forms, the local-only return address, the control confirmation, and
  no other origin allowed. A cookie alone does not show that the person meant a request.

### Break it

Replace `options.RequirePermissions = true;` with
`options.ConfigureEndpoints = group => group.RequireAuthorization();` and run again. The anonymous API call now
answers 302 to the sign-in page instead of 401, every signed-in user may do everything, and a dashboard left
open past its session shows errors until it is reloaded.

### Source trail

- [`dashboard-sign-in.cs`](https://github.com/acta-dotnet/acta/blob/main/learn/400-observability-and-alerts/414-dashboard-sign-in/dashboard-sign-in.cs)
- [Permissions in the operator guide](https://github.com/acta-dotnet/acta/blob/main/docs/operator-guide.md#permissions)
- [`PermissionFilter.cs`](https://github.com/acta-dotnet/acta/blob/main/src/Acta.AspNetCore/Http/PermissionFilter.cs)
- [`PermissionTests.cs`](https://github.com/acta-dotnet/acta/blob/main/tests/Acta.Tests/AspNetCore/PermissionTests.cs)

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/400-observability-and-alerts/414-dashboard-sign-in/dashboard-sign-in.cs)

Verified with every Acta release

`UseLocalDatabase` is a helper of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to record which tenant a job is for](/learn/412-tenant-scope.md)
