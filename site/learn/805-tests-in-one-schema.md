# How to run every test class in one schema

One schema is migrated once for the whole run. Each test class gets a namespace of its own, so its jobs never meet another class's.

## 1. Give this class a namespace of its own

The fixture makes a new name and runs the manifest's jobs under it. The host's worker runs there, and its generated calls and inputs enqueue there.

The lines that matter:

```csharp
Namespace = $"tests-{Guid.NewGuid():N}";
Host = await ActaTestHost.StartAsync(
    (j, schema) =>
    {
        j.UseLocalDatabase(configuration, schema);
        j.OverrideNamespace<OneSchemaJobs>(Namespace);
        j.AddWorker<OneSchemaJobs>();
    },
```

In `ActaHostFixture.cs` (excerpt):

```csharp
public string Namespace { get; private set; } = null!;

public async ValueTask InitializeAsync()
{
    var configuration = new ConfigurationBuilder().AddEnvironmentVariables().Build();

    Namespace = $"tests-{Guid.NewGuid():N}";
    Host = await ActaTestHost.StartAsync(
        (j, schema) =>
        {
            j.UseLocalDatabase(configuration, schema);
            j.OverrideNamespace<OneSchemaJobs>(Namespace);
            j.AddWorker<OneSchemaJobs>();
        },
        new ActaTestHostOptions { Schema = SharedSchema.Name }
    );
}
```

## 2. Hand every class the same schema

`SharedSchema.Name` is one schema name for the whole run. The first host to start migrates the schema, and the others find it migrated.

The lines that matter:

```csharp
    new ActaTestHostOptions { Schema = SharedSchema.Name }
);
```

In `ActaHostFixture.cs` (excerpt):

```csharp
public async ValueTask InitializeAsync()
{
    var configuration = new ConfigurationBuilder().AddEnvironmentVariables().Build();

    Namespace = $"tests-{Guid.NewGuid():N}";
    Host = await ActaTestHost.StartAsync(
        (j, schema) =>
        {
            j.UseLocalDatabase(configuration, schema);
            j.OverrideNamespace<OneSchemaJobs>(Namespace);
            j.AddWorker<OneSchemaJobs>();
        },
        new ActaTestHostOptions { Schema = SharedSchema.Name }
    );
}
```

## 3. Enqueue and run as always

The input enqueues in this class's namespace. `RunOnceAsync(Namespace)` runs a job of that namespace only.

The lines that matter:

```csharp
await Jobs.EnqueueAsync(new Echo("first"), ct: Ct);
Assert.Equal(ActaRunStatus.Completed, await Host.RunOnceAsync(Namespace, Ct));
```

In `OneSchemaTests.cs` (excerpt):

```csharp
public sealed class FirstClassTests(ActaHostFixture acta) : ActaTestBase(acta)
{
    [Fact]
    public async Task Runs_its_own_job_in_its_own_namespace()
    {
        await Jobs.EnqueueAsync(new Echo("first"), ct: Ct);
        Assert.Equal(ActaRunStatus.Completed, await Host.RunOnceAsync(Namespace, Ct));

        var job = Assert.Single((await Jobs.ListAsync(new ListJobsQuery(Namespace, JobName: "echo"), Ct)).Items);
        Assert.Equal(JobStatusCode.Succeeded, job.Status);
        Assert.Equal("first", (await Jobs.GetResultAsync<EchoResult>(job.JobRef, Ct)).Message);
    }
}
```

## 4. Run it

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet test learn/800-testing/805-tests-in-one-schema
```

Runs as a test. This program is a test project: it passes or fails with the test suite.

## Remember

- The project still declares its namespace once, in `[assembly: JobNamespace("one-schema")]`. A host with no override, such as the application's own, stores its jobs under that name and the name in `[Job("echo")]`. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- The override is per host. `j.OverrideNamespace<OneSchemaJobs>(Namespace)` runs that host's worker under the new name, and the host's generated calls and inputs enqueue there.
- Without the override, hosts on one schema share one namespace, and a test that runs the next job of that namespace can run a job another class enqueued.
- `Echo` is stored with each job as its input, and `EchoResult` as its result. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `echo-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](/learn/502-job-versions.md).

[View complete source on GitHub](https://github.com/acta-dotnet/acta/tree/main/learn/800-testing/805-tests-in-one-schema)

Verified with every Acta release

`UseLocalDatabase` is a helper of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to enqueue from a process that runs no worker](/learn/701-enqueue-only.md)
