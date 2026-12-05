# How to use your own services in a handler

The class that holds the handler takes its services in its constructor, from the application's own container.

## 1. Register the service as you would for any other code

The lines that matter:

```csharp
builder.Services.AddSingleton<IEmailSender, ConsoleEmailSender>();
```

In `dependency-injection.cs` (excerpt):

```csharp
[assembly: JobNamespace("dependency-injection")]

var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddSingleton<IEmailSender, ConsoleEmailSender>();

builder.Services.UseActa(j =>
{
    j.UseLocalDatabase(builder.Configuration);
    j.AddWorker<DependencyInjectionJobs>();
});
```

## 2. Take it in the constructor of the handler's class

Acta constructs a fresh handler instance per attempt, injecting constructor dependencies.

`dependency-injection.cs` (excerpt):

```csharp
public sealed class WelcomeJob(IEmailSender sender)
{
    [Job("send-welcome-email")]
    public async Task Handle(SendWelcomeEmail input, CancellationToken ct) =>
        await sender.SendAsync(input.Email, $"Welcome, {input.Name}!", ct);
}
```

## 3. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/000-fundamentals/007-dependency-injection
```

Its output must contain:

```text
[email] to=sam@example.com subject="Welcome, Sam!"
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- An instance handler is resolved through the app's container, so constructor injection is the whole mechanism and no marker interface is needed. A static method suits a handler that needs no service.
- The name in `[Job("send-welcome-email")]` and the namespace in `[assembly: JobNamespace("dependency-injection")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `SendWelcomeEmail` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `send-welcome-email-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](/learn/502-job-versions.md).

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/000-fundamentals/007-dependency-injection/dependency-injection.cs)

Verified with every Acta release

`UseLocalDatabase` is a helper of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to keep several jobs in one class](/learn/006-many-jobs-one-class.md)
