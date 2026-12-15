# How to keep a schedule inside office hours

An availability calendar sets the hours when a schedule can run. You can edit weekday hours and holiday closures in the dashboard without redeploying your app.

## 1. Write the hours as a calendar definition

A `weekly-availability` calendar sets hours by weekday. With `"timeZone": "schedule"`, each schedule reads them in its own time zone. Here `dateOverrides` closes the Friday before the holiday at noon, and `[]` closes the holiday itself. [See the dashboard's Week editor](/assets/learn-office-hours.webp) with Friday's usual closing time changed to 16:00.

The lines that matter:

```csharp
public const string OfficeHours = """
    {
      "kind": "weekly-availability",
      "timeZone": "schedule",
      "weekly": [
        { "days": ["Monday", "Tuesday", "Wednesday", "Thursday", "Friday"], "windows": [["09:00", "12:00"], ["13:00", "17:00"]] }
      ],
      "dateOverrides": { "2027-10-29": [["09:00", "12:00"]], "2027-11-01": [] }
    }
    """;
```

In `office-hours.cs` (excerpt):

```csharp
public static class Definitions
{
    public const string OfficeHours = """
        {
          "kind": "weekly-availability",
          "timeZone": "schedule",
          "weekly": [
            { "days": ["Monday", "Tuesday", "Wednesday", "Thursday", "Friday"], "windows": [["09:00", "12:00"], ["13:00", "17:00"]] }
          ],
          "dateOverrides": { "2027-10-29": [["09:00", "12:00"]], "2027-11-01": [] }
        }
        """;
}
```

## 2. Preview the draft, then publish it

This example publishes the first version in C#. The preview starts on the Friday before a public holiday. It returns the next open windows in UTC, and `Local` displays them in Ljubljana time.

The lines that matter:

```csharp
var draft = await calendars.SaveDraftAsync(officeHours, CalendarRole.Availability, Definitions.OfficeHours);
var friday = new DateTimeOffset(2027, 10, 29, 0, 0, 0, TimeSpan.Zero);
var preview = (await calendars.PreviewAsync(officeHours, draft.Version!.Value, friday, count: 5, timeZoneId: "Europe/Ljubljana"))!;
foreach (var window in preview.Windows)
{
    Console.WriteLine($"open {Local(window.StartUtc, "ddd yyyy-MM-dd HH:mm")} to {Local(window.EndUtc!.Value, "HH:mm")}");
}

await calendars.PublishAsync(officeHours, draft.Version.Value, reasonMessage: "Office hours");
```

In `office-hours.cs` (excerpt):

```csharp
var calendars = seedHost.Services.GetRequiredService<IJobs>().Calendars;

var draft = await calendars.SaveDraftAsync(officeHours, CalendarRole.Availability, Definitions.OfficeHours);
var friday = new DateTimeOffset(2027, 10, 29, 0, 0, 0, TimeSpan.Zero);
var preview = (await calendars.PreviewAsync(officeHours, draft.Version!.Value, friday, count: 5, timeZoneId: "Europe/Ljubljana"))!;
foreach (var window in preview.Windows)
{
    Console.WriteLine($"open {Local(window.StartUtc, "ddd yyyy-MM-dd HH:mm")} to {Local(window.EndUtc!.Value, "HH:mm")}");
}

await calendars.PublishAsync(officeHours, draft.Version.Value, reasonMessage: "Office hours");
current = draft.Version.Value;

await seedHost.StopAsync();
```

## 3. Name the calendar on the schedule

`Availability` names the calendar. Acta reads its hours in `TimeZoneId` and skips ticks outside them. Schedules keep using the current hours while you edit a draft. When you publish it, Acta recalculates the next firing for each schedule that uses the calendar.

The lines that matter:

```csharp
[Schedule("quarter-hourly", "*/15 * * * *", Availability = "office-hours", TimeZoneId = "Europe/Ljubljana")]
```

In `office-hours.cs` (excerpt):

```csharp
public sealed class SyncCrmJob
{
    [Job("sync-crm")]
    [Schedule("quarter-hourly", "*/15 * * * *", Availability = "office-hours", TimeZoneId = "Europe/Ljubljana")]
    public Task Handle(CancellationToken ct)
    {
        Console.WriteLine($"{DateTime.UtcNow:HH:mm:ss} UTC synced the CRM");
        return Task.CompletedTask;
    }
}
```

## 4. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/100-scheduling/112-office-hours
```

Its output must contain:

```text
open Fri 2027-10-29 09:00 to 12:00
open Tue 2027-11-02 09:00 to 12:00
open Tue 2027-11-02 13:00 to 17:00
inside office hours: True
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- **Try it in the dashboard.** After running this example, start the [dashboard sample](/learn/022-dashboard.md) with `Acta__Dashboard__EnableControls=true`. Both use the same SQLite file by default. Open **Calendars**, select the shared `office-hours` calendar and choose **Start a draft from this version**.
- **Close early on Fridays.** In **Week**, change the end of Friday's afternoon window from 17:00 to 16:00. For a single Friday, use **Date overrides** instead. Save the draft and check **Forecast** and **Bound schedules**. Choose **Publish version**, enter a reason and confirm.
- An occurrence outside every window is omitted, never moved to the next opening. A window includes its start and not its end, so a firing exactly at the opening counts and one exactly at the close does not.
- A job on a schedule runs across every deploy, for as long as the application lives. The name in `[Job("sync-crm")]` and the namespace in `[assembly: JobNamespace("crm")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/100-scheduling/112-office-hours/office-hours.cs)

Verified with every Acta release

`UseLocalDatabase` is a helper of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to run a job on the last business day of each month](/learn/113-business-day-schedule.md)
