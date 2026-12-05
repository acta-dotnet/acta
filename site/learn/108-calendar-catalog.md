# How to drive a schedule from a published calendar

A calendar is data that an operator publishes through `jobs.Calendars`. A schedule binds it by name, and a later publication retimes every schedule bound to it in one transaction while workers run.

## 1. Save the calendar as a draft and publish it

A calendar is a JSON definition saved as a draft, then published. `openingHours` names the family `opening-hours` in `sys`, which every namespace binds by its plain name, and `Definitions.OpenAllDay` is a definition open all day, every day. A deploy step names no versions, so it runs again as it is: a definition the latest version already holds saves nothing and answers AlreadyInState with that version, and publishing the current version again changes nothing.

The lines that matter:

```csharp
var draft = await calendars.SaveDraftAsync(openingHours, CalendarRoleCode.Availability, Definitions.OpenAllDay);
Console.WriteLine($"Draft saved: {draft.Action}, version {draft.Version}");
var published = await calendars.PublishAsync(openingHours, draft.Version!.Value, reasonMessage: "Go live");
```

In `calendar-catalog.cs` (excerpt):

```csharp
// Phase 1: the calendar is published before the job that binds it deploys, as an operator would do it from
// the dashboard. An enqueue-only host (no AddWorker) still bootstraps the schema, and the operations need no worker.
{
    var seed = Host.CreateApplicationBuilder(args);
    seed.Services.UseActa(j => j.UseLocalDatabase(seed.Configuration));
    using var seedHost = seed.Build();
    await seedHost.StartAsync();

    var calendars = seedHost.Services.GetRequiredService<IJobs>().Calendars;
    var draft = await calendars.SaveDraftAsync(openingHours, CalendarRoleCode.Availability, Definitions.OpenAllDay);
    Console.WriteLine($"Draft saved: {draft.Action}, version {draft.Version}");
    var published = await calendars.PublishAsync(openingHours, draft.Version!.Value, reasonMessage: "Go live");
    Console.WriteLine($"Published: {published.Action}, version {published.Version} is current");

    await seedHost.StopAsync();
}
```

## 2. Bind the schedule to the calendar by name

`Availability` names the calendar. The schedule fires only inside the windows its current version opens.

The lines that matter:

```csharp
[Schedule("every-10s-in-hours", "PT10S", Availability = "opening-hours")]
```

In `calendar-catalog.cs` (excerpt):

```csharp
public sealed class TickJob
{
    [Job("tick", EventRecording = EventRecordingCode.Failures)]
    [Schedule("every-10s-in-hours", "PT10S", Availability = "opening-hours")]
    public Task Handle(CancellationToken ct)
    {
        Console.WriteLine($"{DateTime.UtcNow:HH:mm:ss} UTC tick");
        return Task.CompletedTask;
    }
}
```

## 3. Publish a change and let it retime the schedule

The publication moves the cursor of every schedule bound to the calendar, in the same transaction. `closed` is the draft saved just above, whose definition has no window today. A publication is refused while a bound schedule has an occurrence that is due and not yet decided; `OverdueDecisionCode.Skip` passes over that occurrence instead, which is what closing today means.

The lines that matter:

```csharp
var result = await jobs.Calendars.PublishAsync(
    openingHours,
    closed.Version.Value,
    overdue: OverdueDecisionCode.Skip,
    reasonMessage: $"Closed on {today}"
);
Console.WriteLine($"Published: {result.Action}; retimed [{string.Join(", ", result.RetimedSchedules)}]");
```

In `calendar-catalog.cs` (excerpt):

```csharp
var result = await jobs.Calendars.PublishAsync(
    openingHours,
    closed.Version.Value,
    overdue: OverdueDecisionCode.Skip,
    reasonMessage: $"Closed on {today}"
);
Console.WriteLine($"Published: {result.Action}; retimed [{string.Join(", ", result.RetimedSchedules)}]");

var schedule = (await jobs.Schedules.GetAsync(new ScheduleLookup("calendar-catalog", "tick", "every-10s-in-hours")))!;
Console.WriteLine($"Next occurrence {schedule.NextOccurrenceAtUtc:O}.");
```

## 4. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/100-scheduling/108-calendar-catalog
```

Its output must contain:

```text
Published: Applied, version 1 is current
 UTC tick
Published: Applied; retimed [calendar-catalog/tick/every-10s-in-hours]
Watching 15s for a tick that must not come...
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- Workers never publish a calendar. A deploy step saves the draft, previews it and publishes it before the deploy of the jobs that name it, and a deploy that finds a calendar unpublished fails and writes nothing. Saving a definition the latest version already holds writes nothing, so the step runs again as it is.
- A job on a schedule runs across every deploy, for as long as the application lives. The name in `[Job("tick")]` and the namespace in `[assembly: JobNamespace("calendar-catalog")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/100-scheduling/108-calendar-catalog/calendar-catalog.cs)

Verified with every Acta release

`UseLocalDatabase` is a helper of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to keep a schedule inside office hours](/learn/112-office-hours.md)
