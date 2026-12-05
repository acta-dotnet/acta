# How to give a schedule a first and a last day

A schedule for a campaign runs only inside the campaign. `StartAtUtc` and `EndBeforeUtc` bound its occurrences, and past the end it simply has none left.

## 1. Bound the schedule to its campaign

Both are instants in UTC, written exactly as `yyyy-MM-ddTHH:mm:ssZ`; any other form stops the build. The first occurrence is the first the expression produces at or after the start, and the last is the last one before the end.

The lines that matter:

```csharp
[Job("remind-about-sale")]
[Schedule("summer-sale-2020", "0 9 * * *", StartAtUtc = "2020-06-01T00:00:00Z", EndBeforeUtc = "2020-06-15T00:00:00Z")]
[Schedule("anniversary-2099", "0 9 * * *", StartAtUtc = "2099-06-01T00:00:00Z", EndBeforeUtc = "2099-06-04T00:00:00Z")]
public Task Handle(CancellationToken ct) => Task.CompletedTask;
```

In `schedule-start-and-end.cs` (excerpt):

```csharp
public sealed class RemindAboutSaleJob
{
    [Job("remind-about-sale")]
    [Schedule("summer-sale-2020", "0 9 * * *", StartAtUtc = "2020-06-01T00:00:00Z", EndBeforeUtc = "2020-06-15T00:00:00Z")]
    [Schedule("anniversary-2099", "0 9 * * *", StartAtUtc = "2099-06-01T00:00:00Z", EndBeforeUtc = "2099-06-04T00:00:00Z")]
    public Task Handle(CancellationToken ct) => Task.CompletedTask;
}
```

## 2. See the occurrences a bounded schedule has left

The anniversary is far ahead, so nothing fires yet. A preview asked for five answers the three the bounds allow: the mornings of the first, second and third of June. The fourth is the end, and the end is not included.

The lines that matter:

```csharp
var anniversary = new ScheduleLookup("schedule-start-and-end", "remind-about-sale", "anniversary-2099");
var preview = await schedules.PreviewAsync(anniversary, count: 5);
```

In `schedule-start-and-end.cs` (excerpt):

```csharp
using var host = builder.Build();
await host.StartAsync();

var schedules = host.Services.GetRequiredService<IJobs>().Schedules;

var anniversary = new ScheduleLookup("schedule-start-and-end", "remind-about-sale", "anniversary-2099");
var preview = await schedules.PreviewAsync(anniversary, count: 5);
Console.WriteLine(
    $"anniversary-2099 fires {preview!.NextOccurrencesUtc.Count} times: {string.Join(", ", preview.NextOccurrencesUtc.Select(at => at.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)))}"
);
```

## 3. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/100-scheduling/118-schedule-start-and-end
```

Its output must contain:

```text
anniversary-2099 fires 3 times: 2099-06-01 09:00, 2099-06-02 09:00, 2099-06-03 09:00
summer-sale-2020 has no next occurrence: True
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- `StartAtUtc` and `EndBeforeUtc` are instants in UTC, written with a `Z`: `2027-12-01T00:00:00Z`. Either may be left out. A start that is not earlier than its end is a build error.
- The end is not included: an occurrence that falls exactly on it does not fire.
- The bounds are on the occurrences' own times, not on when they run. An occurrence from before the end that is decided after it is handled like any late occurrence, by `MisfireStrategy`.
- Past the end the schedule has no next occurrence and reads `exhausted`. Nothing is deleted and no event marks it.
- A later build may move the end. The schedule then takes its times from the new bounds.
- A job on a schedule runs across every deploy, for as long as the application lives. The name in `[Job("remind-about-sale")]` and the namespace in `[assembly: JobNamespace("schedule-start-and-end")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.

## Check yourself

1. A schedule fires at 09:00 every day and has `EndBeforeUtc = "2099-06-04T00:00:00Z"`. Which is its last occurrence?
   - a) The morning of June 3
   - b) The morning of June 4
   - c) Midnight of June 4
   - Answer: a. The end is not included, and the last occurrence is the last one before it.

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/100-scheduling/118-schedule-start-and-end/schedule-start-and-end.cs)

Verified with every Acta release

`UseLocalDatabase` is a helper of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to drive a schedule from a published calendar](/learn/108-calendar-catalog.md)
