# How to record which tenant a job is for

`TenantName` on the enqueue records which tenant a job is for. Its children inherit the tenant, the job list filters by it, and an enqueue for an unknown or a suspended tenant is refused.

## 1. Register the tenant

A tenant is a row in the catalog. An enqueue names it, and the name must resolve to a tenant that is not suspended.

The lines that matter:

```csharp
var acmeId = (await operations.Tenants.RegisterAsync("acme", "Acme GmbH", "Active customer used by the lab")).TenantId;
```

In `tenant-scope.cs` (excerpt):

```csharp
using var host = builder.Build();
await host.StartAsync();
var jobs = host.Services.GetRequiredService<IJobs>();
var operations = host.Services.GetRequiredService<IActaOperations>();

var acmeId = (await operations.Tenants.RegisterAsync("acme", "Acme GmbH", "Active customer used by the lab")).TenantId;
await operations.Tenants.RegisterAsync("held-customer", "Held customer");
await operations.Tenants.SuspendAsync("held-customer", "Held for the lab's rejection demo");

var runId = $"tenant-scope-{Guid.CreateVersion7():N}";
```

## 2. Name the tenant when you enqueue

An enqueue that names an unknown or a suspended tenant throws `EnqueueRejectedException`, and its `Reason` says which.

The lines that matter:

```csharp
var parent = await jobs.EnqueueAsync(new ExportAccount("acme"), options => options.TenantName("acme").CorrelationKey(runId));
```

In `tenant-scope.cs` (excerpt):

```csharp
var acmeId = (await operations.Tenants.RegisterAsync("acme", "Acme GmbH", "Active customer used by the lab")).TenantId;
await operations.Tenants.RegisterAsync("held-customer", "Held customer");
await operations.Tenants.SuspendAsync("held-customer", "Held for the lab's rejection demo");

var runId = $"tenant-scope-{Guid.CreateVersion7():N}";

var parent = await jobs.EnqueueAsync(new ExportAccount("acme"), options => options.TenantName("acme").CorrelationKey(runId));
var parentTerminal = await WaitForAsync(jobs, parent.JobRef, static snapshot => snapshot.Status.IsFinished, "tenant parent to finish");
if (parentTerminal.Status != JobStatusCode.Succeeded)
{
    throw new InvalidOperationException($"Tenant parent {parentTerminal.JobRef} ended {parentTerminal.Status}.");
}
```

## 3. List the jobs of one tenant

The filter finds the parent and the child that inherited its tenant.

The lines that matter:

```csharp
var byTenant = await operations.Ledger.ListJobsAsync(
    new ListJobsQuery(JobNamespace: jobNamespace, TenantId: acmeId, CorrelationKey: runId, IncludeTotal: true)
);
```

In `tenant-scope.cs` (excerpt):

```csharp
var byTenant = await operations.Ledger.ListJobsAsync(
    new ListJobsQuery(JobNamespace: jobNamespace, TenantId: acmeId, CorrelationKey: runId, IncludeTotal: true)
);
Console.WriteLine(
    $"Ledger tenant + correlation filter returned {byTenant.TotalCount} current-run Acme job(s): parent and inherited child."
);
```

## 4. The job it acts on

`tenant-scope.cs` (excerpt):

```csharp
public static class ExportAccountJob
{
    [Job("export-account")]
    public static async Task Handle(ExportAccount input, JobContext context, CancellationToken ct)
    {
        // No TenantName override: the child inherits the parent's resolved tenant_id.
        await context.CallChildAsync("write-export", new WriteExport(input.TenantName), ct);
    }

    [Job("write-export")]
    public static void Write(WriteExport input) => Console.WriteLine($"wrote account export for {input.TenantName}");

    [Job("tenant-lifecycle-probe")]
    public static void Probe(TenantLifecycleProbe input) =>
        Console.WriteLine($"work accepted before suspension still ran for {input.TenantName}");
}
```

## 5. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/400-observability-and-alerts/412-tenant-scope
```

Its output must contain:

```text
wrote account export for acme
returned 2 current-run Acme job(s): parent and inherited child.
enqueue for 'missing-customer' rejected: TenantUnknown
enqueue for 'held-customer' rejected: TenantSuspended
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- `"write-export"` is how `export-account` finds the child it already started. A renamed child is new work.
- The names in `[Job("export-account")]`, `[Job("write-export")]` and `[Job("tenant-lifecycle-probe")]` are stored with every job. Treat them as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `ExportAccount` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `export-account-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](/learn/502-job-versions.md).

## The lab behind it: tenant is who the work is about

This program is an Engineering Lab: beside the how-to it prints the rows that show what happened, and its notes weigh the design against the alternatives.

### The problem

Multi-tenant work needs filtering, audit attribution, lifecycle guards, and child inheritance. A string
tag can label work, but it cannot reject an unknown or suspended customer atomically at enqueue.

### Common approaches

- Use a namespace/queue per tenant.
- Use a database per tenant for hard isolation.
- Partition a broker by tenant name.
- Attach unvalidated tags only.
- Resolve a tenant name through an Acta-owned catalog.

### Why this design

Namespace answers “who owns and executes this work?” Tenant answers “who is this work about?” Acta
resolves an active `TenantName` to `tenant_id` on insert, stamps events, inherits it to children, exposes
tenant filtering, and rejects unknown or suspended tenants.

### Trade-offs

A shared database/catalog is an audit and control boundary, not hard data isolation. Existing in-flight
jobs are not cancelled when a tenant is suspended. Tenant cardinality and query/index pressure still
land on the shared store.

### Run the experiment

```bash
dotnet run --project learn/400-observability-and-alerts/412-tenant-scope
```

### Rows to inspect

Run with `--all-columns` to execute the visible `SELECT *` Explore query first. The default Notice
queries select the fields that prove the lesson, and the text below explains their meaning.

The lab uses `jobs_view` and `events_view`, joining the internal tenant catalog only to decode the tenant name.
It proves parent/child inheritance and also exercises the operator ledger read `IActaOperations.Ledger.ListJobsAsync` with its tenant filter and a fresh
correlation key, so repeated runs still report exactly the current parent and child. Application code
should use `IActaOperations.Tenants` and `IJobs`; the underlying catalog table is not a compatibility contract.

### Break it

The default run rejects both an unknown and an already suspended tenant. Also run:

```bash
dotnet run --project learn/400-observability-and-alerts/412-tenant-scope -- --suspend-active
```

The mode accepts one delayed job while `acme` is active, suspends the tenant, proves a new enqueue is
rejected, and then proves the already accepted job was not cancelled. It resumes `acme` afterward so
the shared local database remains repeatable.

### When not to use

Use separate databases or stronger infrastructure isolation for regulatory/data-residency boundaries.
Use queue partitioning when tenant ordering and throughput isolation are the primary goals. Tags are
enough when the label needs no validation or lifecycle.

### Source trail

- [The related Engineering Lab](https://github.com/acta-dotnet/acta/blob/main/docs/engineering-labs.md)
- [`tenant-scope.cs`](https://github.com/acta-dotnet/acta/blob/main/learn/400-observability-and-alerts/412-tenant-scope/tenant-scope.cs)
- [`ITenants.cs`](https://github.com/acta-dotnet/acta/blob/main/src/Acta/Operations/Tenants/ITenants.cs)
- [`EnqueueJobTenantSpec.cs`](https://github.com/acta-dotnet/acta/blob/main/tests/Acta.Tests.Conformance/Operations/Jobs/EnqueueJobTenantSpec.cs)

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/400-observability-and-alerts/412-tenant-scope/tenant-scope.cs)

Verified with every Acta release

`UseLocalDatabase` and `LearnLab` are helpers of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to carry a correlation key from parent to child](/learn/408-correlation-id.md)
