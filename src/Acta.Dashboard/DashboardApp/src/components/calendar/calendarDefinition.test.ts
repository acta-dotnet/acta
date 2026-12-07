import { test } from 'node:test';
import assert from 'node:assert/strict';
import {
  definitionTemplate,
  emptyWeekly,
  forecastSummary,
  minutesOf,
  openMinutes,
  previewDiff,
  secondsOf,
  weeklyEditText,
  weeklyFromJson,
  weeklyProblems,
  weeklyToJson,
  windowKey,
  windowProblem,
  windowSpans
} from './calendarDefinition.ts';

const officeHours =
  '{"kind":"weekly-availability","timeZone":"schedule","weekly":[{"days":["Monday","Tuesday","Wednesday","Thursday","Friday"],"windows":[["09:00","12:00"],["13:00","17:00"]]}],"dateOverrides":{"2027-12-25":[]},"excludedRanges":[{"from":"2027-08-01","to":"2027-08-14"}]}';

test('a weekly-availability reads into per-day windows, overrides, and exclusions', () => {
  const model = weeklyFromJson(officeHours);
  assert.ok(model);
  assert.equal(model.timeZone, 'schedule');
  assert.deepEqual(model.days.Monday, [
    { from: '09:00', to: '12:00' },
    { from: '13:00', to: '17:00' }
  ]);
  assert.deepEqual(model.days.Saturday, []);
  assert.deepEqual(model.dateOverrides, [{ date: '2027-12-25', windows: [] }]);
  assert.deepEqual(model.excludedRanges, [{ from: '2027-08-01', to: '2027-08-14' }]);
});

test('the model writes back as grouped weekday rules and round-trips', () => {
  const model = weeklyFromJson(officeHours)!;
  const text = weeklyToJson(model);
  const written = JSON.parse(text);
  assert.deepEqual(written.weekly, [
    { days: ['Monday', 'Tuesday', 'Wednesday', 'Thursday', 'Friday'], windows: [['09:00', '12:00'], ['13:00', '17:00']] }
  ]);
  assert.deepEqual(written.dateOverrides, { '2027-12-25': [] });
  assert.deepEqual(weeklyFromJson(text), model);
});

test('days whose windows differ get their own rule, in weekday order', () => {
  const model = emptyWeekly();
  model.days.Saturday = [{ from: '10:00', to: '14:00' }];
  const written = JSON.parse(weeklyToJson(model));
  assert.deepEqual(written.weekly.map((rule: { days: string[] }) => rule.days), [
    ['Monday', 'Tuesday', 'Wednesday', 'Thursday', 'Friday'],
    ['Saturday']
  ]);
});

test("a day named by two rules keeps both rules' windows", () => {
  const model = weeklyFromJson(
    '{"kind":"weekly-availability","weekly":[{"days":["Monday"],"windows":[["08:00","10:00"]]},{"days":["Monday"],"windows":[["14:00","16:00"]]}]}'
  );
  assert.deepEqual(model?.days.Monday, [
    { from: '08:00', to: '10:00' },
    { from: '14:00', to: '16:00' }
  ]);
});

test('text that is not a weekly-availability the editor can reproduce stays in the JSON editor', () => {
  assert.equal(weeklyFromJson('{"kind":"union","of":[]}'), null);
  assert.equal(weeklyFromJson('not json'), null);
  assert.equal(weeklyFromJson('{"kind":"weekly-availability","weekly":[{"days":["Funday"],"windows":[]}]}'), null);
  assert.equal(weeklyFromJson('{"kind":"weekly-availability","weekly":[],"extra":1}'), null);
  assert.equal(weeklyFromJson('{"kind":"weekly-availability","weekly":[{"days":["Monday"],"windows":[["09:00"]]}]}'), null);
});

test('window geometry wraps an overnight window onto two spans', () => {
  assert.deepEqual(windowSpans({ from: '09:00', to: '12:00' }), [{ left: 37.5, width: 12.5 }]);
  assert.deepEqual(windowSpans({ from: '22:00', to: '02:00' }), [
    { left: (22 / 24) * 100, width: (2 / 24) * 100 },
    { left: 0, width: (2 / 24) * 100 }
  ]);
  assert.deepEqual(windowSpans({ from: '09:00', to: '09:00' }), []);
  assert.equal(openMinutes([{ from: '22:00', to: '02:00' }, { from: '09:00', to: '10:30' }]), 330);
});

test("window problems use the compiler's words", () => {
  assert.equal(windowProblem({ from: '09:00', to: '17:00' }), null);
  assert.equal(windowProblem({ from: '00:00', to: '24:00' }), null);
  assert.equal(windowProblem({ from: '09:00', to: '24:00' }), null);
  assert.equal(windowProblem({ from: '09:00:00', to: '09:00:30' }), null);
  assert.equal(windowProblem({ from: '09:00:30', to: '09:00:00' }), null);
  assert.equal(windowProblem({ from: '24:00', to: '09:00' }), 'a time is HH:mm or HH:mm:ss.');
  assert.equal(windowProblem({ from: '09:00', to: '24:00:00' }), 'a time is HH:mm or HH:mm:ss.');
  assert.equal(windowProblem({ from: '9am', to: '17:00' }), 'a time is HH:mm or HH:mm:ss.');
  assert.match(windowProblem({ from: '09:00', to: '09:00' }) ?? '', /ends after it starts/);
  assert.match(windowProblem({ from: '09:00:30', to: '09:00:30' }) ?? '', /ends after it starts/);
  assert.match(windowProblem({ from: '09:00', to: '09:00:00' }) ?? '', /ends after it starts/);
  assert.equal(minutesOf('23:59:30'), 1439);
  assert.equal(minutesOf('24:00'), null);
  assert.equal(secondsOf('24:00'), null);
  assert.equal(secondsOf('24:00', true), 86400);
  assert.equal(secondsOf('09:00:30'), 32430);
  assert.deepEqual(windowSpans({ from: '00:00', to: '24:00' }), [{ left: 0, width: 100 }]);
  assert.equal(openMinutes([{ from: '00:00', to: '24:00' }]), 1440);
  assert.equal(windowSpans({ from: '09:00:00', to: '09:00:30' }).length, 1);
});

test('a visual edit ending where it started restores the original text', () => {
  const original = JSON.stringify(
    { kind: 'weekly-availability', weekly: [{ days: ['Monday'], windows: [['09:00', '17:00']] }] },
    null,
    2
  );
  const initial = weeklyFromJson(original)!;
  const baseline = weeklyToJson(initial);
  const edited = { ...initial, days: { ...initial.days, Monday: [{ from: '09:00', to: '18:00' }] } };
  assert.notEqual(weeklyEditText(edited, original, baseline), original);
  const reverted = { ...edited, days: { ...edited.days, Monday: [{ from: '09:00', to: '17:00' }] } };
  assert.equal(weeklyEditText(reverted, original, baseline), original);
});

test('the model reports its problems naming the place the compiler would', () => {
  const model = emptyWeekly();
  model.days.Monday = [{ from: '09:00', to: '09:00' }];
  model.dateOverrides = [{ date: '25-12-2027', windows: [] }];
  model.excludedRanges = [
    { from: '2027-08-14', to: '2027-08-01' },
    { fromUtc: '2027-01-01T00:00:00Z', toUtc: '2026-01-01T00:00:00Z' }
  ];
  const problems = weeklyProblems(model);
  assert.match(problems[0], /^Monday window 1: a window ends after it starts/);
  assert.equal(problems[1], 'dateOverrides[0]: a date is yyyy-MM-dd.');
  assert.equal(problems[2], 'excludedRanges[0]: to must not be before from.');
  assert.equal(problems[3], 'excludedRanges[1]: toUtc must be after fromUtc.');

  const empty = emptyWeekly();
  for (const day of Object.keys(empty.days) as (keyof typeof empty.days)[]) empty.days[day] = [];
  assert.deepEqual(weeklyProblems(empty), ['a weekly-availability needs weekly rules or date overrides.']);
});

test('templates give each role a definition that compiles', () => {
  const availability = JSON.parse(definitionTemplate('availability'));
  assert.equal(availability.kind, 'weekly-availability');
  assert.equal(availability.weekly[0].days.length, 5);
  const occurrence = JSON.parse(definitionTemplate('occurrence'));
  assert.equal(occurrence.kind, 'daily-local-time');
  assert.deepEqual(occurrence.times, ['09:00']);
});

test('the preview diff names what a publication adds and removes', () => {
  const diff = previewDiff(['a', 'b', 'c'], ['b', 'c', 'd']);
  assert.deepEqual([...diff.added], ['a']);
  assert.deepEqual([...diff.removed], ['d']);
  assert.equal(windowKey({ startUtc: '2027-01-04T08:00:00Z', endUtc: null }), '2027-01-04T08:00:00Z/open');
});

test('the forecast summary counts what publishing adds and removes over the longer forecast', () => {
  const window = (day: string, end: string | null = `2027-01-${day}T17:00:00Z`) => ({ startUtc: `2027-01-${day}T09:00:00Z`, endUtc: end });
  const preview = {
    role: 'availability',
    version: 3,
    currentVersion: 2,
    occurrencesUtc: [],
    currentOccurrencesUtc: [],
    windows: [window('04'), window('05'), window('09')],
    currentWindows: [window('04'), window('05', null)],
    schedules: [],
    schedulesTotal: 0,
    overdueTotal: 0
  };
  // An open-ended window is its own entry, so closing it reads as one removed and one added.
  assert.equal(forecastSummary(preview, 10), '2 added, 1 removed over the next 3 windows.');
  assert.equal(
    forecastSummary({ ...preview, role: 'occurrence', occurrencesUtc: ['2027-01-04T16:00:00Z'], currentOccurrencesUtc: ['2027-01-04T16:00:00Z'] }, 10),
    '0 added, 0 removed over the next 1 occurrence.'
  );
  assert.equal(forecastSummary({ ...preview, currentVersion: null }, 10), 'No version is current yet, so all 3 windows ahead are new.');
  assert.equal(forecastSummary({ ...preview, currentVersion: null, windows: [] }, 10), 'No windows ahead, and no version is current yet.');
  assert.equal(forecastSummary({ ...preview, currentVersion: 3 }, 10), null);
  assert.equal(forecastSummary(undefined, 10), null);
});

test('the forecast summary compares only up to the earlier cutoff, so an entry a list stopped short of is never a change', () => {
  const instant = (day: number) => `2027-02-${String(day).padStart(2, '0')}T16:00:00Z`;
  const tenCurrent = Array.from({ length: 10 }, (_, i) => instant(i + 2));
  const occurrence = {
    role: 'occurrence',
    version: 3,
    currentVersion: 2,
    occurrencesUtc: [instant(1), ...tenCurrent.slice(0, 9)],
    currentOccurrencesUtc: tenCurrent,
    windows: [],
    currentWindows: [],
    schedules: [],
    schedulesTotal: 0,
    overdueTotal: 0
  };
  // The draft adds one earlier instant, so its ten stop a day before the current version's tenth.
  assert.equal(forecastSummary(occurrence, 10), '1 added, 0 removed over the next 10 occurrences.');
  // A list shorter than the count is complete: what the draft no longer has is removed, however far ahead.
  assert.equal(forecastSummary({ ...occurrence, occurrencesUtc: tenCurrent.slice(0, 2) }, 10), '0 added, 8 removed over the next 10 occurrences.');
});
