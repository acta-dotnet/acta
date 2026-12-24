# How to run a job every day at a set hour in your time zone

## Remember

- A schedule is written by a deploy: `jobs migrate` or `jobs deploy` in production, the development start on your own machine. Once a namespace has been deployed that way, a new or changed schedule takes `jobs deploy`.
- Each day runs as its own job by default (`PerOccurrence`). A job declared `ScheduledDelivery = ScheduledDelivery.Permanent` instead shares one job and keeps its step results from Monday to Tuesday, so it puts the day in a step's name. The rare job that must drop all a firing recorded ends with a reset: [start each firing of a recurring job clean](../../200-durable-execution/214-reset-state/).
- The occurrences that come due while no worker is up run once, late, when a worker is back, unless the schedule says otherwise. [Decide what happens to runs a schedule missed](../106-schedule-misfire/) shows the other choices.
- On the night the clocks change, a cron that names an hour they skip fires at the moment they jump, and one that names an hour they repeat fires once, in its first pass. An hour outside 01:00 to 03:00 local time meets neither in most zones.
- A time zone id is an IANA zone id (such as `"Europe/Berlin"`) or `"UTC"`. Windows ids and `"localtime"` are refused, and an unresolvable id fails the deploy, so a typo never ships a schedule that fires at the wrong hour.
- An interval such as `"PT15S"` or `"10s"` is a fixed gap between firings and takes no time zone.
- The handler does its bounded work and returns. Never loop or sleep inside it to wait for the next day: the schedule brings the next firing.
- When each night is its own piece of business, with its own retries and result, [make every occurrence its own job](../110-per-occurrence-delivery/).
- The firing the release check reads comes from `demo-tick`, the interval schedule. The 08:00 schedule would take a day to show, so the program prints the time zone it was stored with and its next occurrence.
- A job on a schedule runs across every deploy, for as long as the application lives. The name in `[Job("daily-digest")]` and the namespace in `[assembly: JobNamespace("timezone-schedule")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.

## Check yourself

**The schedule is `"0 8 * * *"` with `TimeZoneId = "Europe/Berlin"`. In July Berlin is two hours ahead of UTC. When does the job fire, in UTC?**

- 06:00
- 07:00
- 08:00

<details><summary>Answer</summary>

06:00. The cron is read on the Berlin wall clock, so 08:00 there is 06:00 UTC in summer and 07:00 UTC in winter. The local hour stays the same all year.

</details>
