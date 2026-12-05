# How to give a schedule a first and a last day

## Remember

- `StartAtUtc` and `EndBeforeUtc` are instants in UTC, written with a `Z`: `2027-12-01T00:00:00Z`. Either may be left out. A start that is not earlier than its end is a build error.
- The end is not included: an occurrence that falls exactly on it does not fire.
- The bounds are on the occurrences' own times, not on when they run. An occurrence from before the end that is decided after it is handled like any late occurrence, by `MisfireStrategy`.
- Past the end the schedule has no next occurrence and reads `exhausted`. Nothing is deleted and no event marks it.
- A later build may move the end. The schedule then takes its times from the new bounds.
- A job on a schedule runs across every deploy, for as long as the application lives. The name in `[Job("remind-about-sale")]` and the namespace in `[assembly: JobNamespace("schedule-start-and-end")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.

## Check yourself

**A schedule fires at 09:00 every day and has `EndBeforeUtc = "2099-06-04T00:00:00Z"`. Which is its last occurrence?**

- The morning of June 3
- The morning of June 4
- Midnight of June 4

<details><summary>Answer</summary>

The morning of June 3. The end is not included, and the last occurrence is the last one before it.

</details>
