# How to keep finished jobs for a set time

A finished job is kept for 90 days and then deleted. One setting changes that for the whole app, and a job that should go sooner or stay longer says so itself.

## 1. Set how long the app keeps a finished job

Without this line every finished job is kept 90 days. The time counts from the moment a job finishes. Events are kept for this time too, whatever a single job says for itself, and alerts for this time at most: a job that goes sooner takes its settled alerts with it.

The lines that matter:

```csharp
j.ConfigureOptions(o => o.Retention = TimeSpan.FromDays(30));
```

In `job-retention.cs` (excerpt):

```csharp
var builder = Host.CreateApplicationBuilder(args);

builder.Services.UseActa(j =>
{
    j.UseLocalDatabase(builder.Configuration);
    j.ConfigureOptions(o => o.Retention = TimeSpan.FromDays(30));
    j.AddWorker<JobRetentionJobs>();
});

using var host = builder.Build();
await host.StartAsync();
```

## 2. Let one job say otherwise

A payment is asked about long after a newsletter is forgotten. `JobRetention` on the job wins over the app's setting for the job itself: a duration in days, hours, minutes or seconds, or `"never"`.

The lines that matter:

```csharp
[Job("charge-card", JobRetention = "365d")]
public static void Charge(ChargeCard charge) { }
```

In `job-retention.cs` (excerpt):

```csharp
public static class RetentionJobs
{
    [Job("send-newsletter")]
    public static void Newsletter(SendNewsletter issue) { }

    [Job("charge-card", JobRetention = "365d")]
    public static void Charge(ChargeCard charge) { }
}
```

## 3. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/700-topology-and-deployment/714-job-retention
```

Its output must contain:

```text
Kept when nothing is set: 90 days
send-newsletter is kept 30 days, the app's setting
charge-card is kept 365 days, its own
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- With nothing set, a finished job is kept 90 days. `Retention` changes that for the whole app, and `JobRetention` on a job wins over it for that job.
- A job keeps the date it finished with. A changed `Retention` or `JobRetention` applies to the jobs that finish after the deploy that carries it.
- `JobRetention` keeps the job. Its events and alerts still go once the app's `Retention` has passed, so a job kept a year under a 30-day `Retention` is there with its result and without its event history. A job that goes sooner than `Retention` takes its settled alerts with it, an open incident included: no alert outlives its job.
- Deleting is the work of `sys.retention`, a job Acta runs every hour in each namespace. Nothing is deleted the instant its time is up.
- A job is kept past its date while an alert of its is still undelivered, and a child is kept until its parent has finished and is due as well.
- No call deletes a job sooner. Retention removes Acta's record of finished work and nothing of your own data.
- Applications that deploy the same namespace set the same `Retention`: the deploy writes it to each job's definition.
- The names in `[Job("send-newsletter")]` and `[Job("charge-card")]` and the namespace in `[assembly: JobNamespace("job-retention")]` are stored with every job. Treat them as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `SendNewsletter` and `ChargeCard` are stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `charge-card-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](/learn/502-job-versions.md).

## Check yourself

1. An app keeps finished jobs 90 days. A deploy changes `Retention` to 30 days. What happens to a job that finished yesterday?
   - a) It is deleted 30 days after it finished
   - b) It is deleted 90 days after it finished: it keeps the date it finished with
   - c) It is deleted at once, with every job older than 30 days
   - Answer: b. The new time applies to jobs that finish after the deploy.

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/700-topology-and-deployment/714-job-retention/job-retention.cs)

Verified with every Acta release

`UseLocalDatabase` is a helper of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to enqueue from a process that runs no worker](/learn/701-enqueue-only.md)
