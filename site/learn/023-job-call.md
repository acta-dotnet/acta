# How to enqueue by the job's generated call

The manifest's generated call names the job and takes its handler's parameters, several of them as one input.

## 1. Enqueue through the generated call

The manifest's generated call names the job and takes its handler's parameters; the namespace resolves from the registered manifest, and nothing is inferred from the input's type.

The lines that matter:

```csharp
var single = await jobs.EnqueueAsync(JobCallJobs.Hello(new Hello("World")));
var several = await jobs.EnqueueAsync(JobCallJobs.Greet("Ada", 3), o => o.IdempotencyKey("greet-ada"));
```

In `job-call.cs` (excerpt):

```csharp
var builder = Host.CreateApplicationBuilder(args);

builder.Services.UseActa(j =>
{
    j.UseLocalDatabase(builder.Configuration);
    j.Run<JobCallJobs>("job-call");
});

using var host = builder.Build();
await host.StartAsync();

var jobs = host.Services.GetRequiredService<IJobs>();

var single = await jobs.EnqueueAsync(JobCallJobs.Hello(new Hello("World")));
var several = await jobs.EnqueueAsync(JobCallJobs.Greet("Ada", 3), o => o.IdempotencyKey("greet-ada"));
Console.WriteLine($"Enqueued hello as {single.JobRef} and greet as {several.JobRef}.");

await host.WaitForShutdownAsync();
await host.StopAsync();
```

## 2. Give a handler several parameters

Several input parameters travel as one generated record, JobCallJobs.GreetArgs, stored as {"name":..,"times":..}.

The lines that matter:

```csharp
[Job("greet")]
public static void Greet(string name, int times)
{
    for (var i = 0; i < times; i++)
    {
        Console.WriteLine($"Greetings, {name}!");
    }
}
```

In `job-call.cs` (excerpt):

```csharp
public static class HelloJobs
{
    [Job("hello")]
    public static void Handle(Hello input) => Console.WriteLine($"Hello, {input.Name}!");

    [Job("greet")]
    public static void Greet(string name, int times)
    {
        for (var i = 0; i < times; i++)
        {
            Console.WriteLine($"Greetings, {name}!");
        }
    }
}
```

## 3. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/000-fundamentals/023-job-call
```

Its output must contain:

```text
Hello, World!
Greetings, Ada!
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- The names in `[Job("hello")]` and `[Job("greet")]`, and the namespace in `Run<JobCallJobs>("job-call")`, are stored with every job. Treat them as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `Hello` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `hello-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](/learn/502-job-versions.md).

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/000-fundamentals/023-job-call/job-call.cs)

Verified with every Acta release

`UseLocalDatabase` is a helper of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to enqueue a job by its name](/learn/020-raw-enqueue.md)
