import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';
import { JOB_STATUSES, consecutiveFailuresText, displayFormatter, failureCountText, parseUtcDateTimeInput } from './format.ts';

test("the jobs filter offers every status the server's jobs list accepts", () => {
  const openApi = JSON.parse(readFileSync(new URL('../../../../docs/reference/openapi.json', import.meta.url), 'utf8'));
  const status = openApi.paths['/v1/jobs'].get.parameters
    .map((p: { $ref?: string; name?: string }) => (p.$ref ? openApi.components.parameters[p.$ref.split('/').pop()!] : p))
    .find((p: { name: string }) => p.name === 'status');
  // A code family: the parameter references its schema, whose standard enum lists the values the server writes and accepts.
  const family = openApi.components.schemas[status.schema.$ref.split('/').pop()];
  const known: string[] = family.enum;
  assert.deepEqual([...JOB_STATUSES].sort(), known.filter((s: string) => s !== 'unspecified').sort());
});

test('numbers use Latin digits, a decimal point, and no grouping', () => {
  assert.equal(displayFormatter.number(1234567.89), '1234567.89');
  assert.equal(displayFormatter.number(-1234567.89), '-1234567.89');
  assert.equal(Object.isFrozen(displayFormatter), true);
});

test('human measurements retain invariant numeric formatting', () => {
  const now = Date.parse('2026-01-01T00:00:00Z');
  assert.equal(displayFormatter.duration(12345 * 86400), '12345d 0h');
  assert.equal(displayFormatter.relativeTime(new Date(now + 12345 * 86400000).toISOString(), now), 'in 12345d');
  assert.equal(displayFormatter.bytes(1536), '1.5 KB');
  assert.equal(displayFormatter.bytes(1023), '1023 B');
  assert.equal(displayFormatter.milliseconds(1234567), '1234567 ms');
});

test('an execution duration reads in milliseconds, then seconds, then the duration form', () => {
  assert.equal(displayFormatter.durationMs(0), '<1 ms');
  assert.equal(displayFormatter.durationMs(7), '7 ms');
  assert.equal(displayFormatter.durationMs(240), '240 ms');
  assert.equal(displayFormatter.durationMs(1000), '1 s');
  assert.equal(displayFormatter.durationMs(1800), '1.8 s');
  assert.equal(displayFormatter.durationMs(59_000), '59 s');
  assert.equal(displayFormatter.durationMs(90_000), '1m 30s');
  assert.equal(displayFormatter.durationMs(2_100_000_000), '24d 7h');
});

test('a share is cut, never rounded, so only a whole reads 100% and only nothing reads 0%', () => {
  assert.equal(displayFormatter.percent(0, 5000), '0%');
  assert.equal(displayFormatter.percent(1, 5000), '<0.1%');
  assert.equal(displayFormatter.percent(1, 1000), '0.1%');
  assert.equal(displayFormatter.percent(24, 1000), '2.4%');
  assert.equal(displayFormatter.percent(2, 100), '2.0%');
  assert.equal(displayFormatter.percent(57, 100), '57%');
  assert.equal(displayFormatter.percent(4999, 5000), '99%');
  assert.equal(displayFormatter.percent(3, 3), '100%');
});

test('zoned timestamps use fixed ISO order with DST offset and IANA zone', () => {
  assert.equal(
    displayFormatter.timestampInZone('2026-07-15T06:26:52Z', 'Europe/Ljubljana'),
    '2026-07-15 08:26:52 +02:00 [Europe/Ljubljana]'
  );
  assert.equal(
    displayFormatter.timestampInZone('2026-01-15T07:26:52Z', 'Europe/Ljubljana'),
    '2026-01-15 08:26:52 +01:00 [Europe/Ljubljana]'
  );
  assert.equal(
    displayFormatter.timestampInZone('2026-07-15T06:26:52Z', 'UTC'),
    '2026-07-15 06:26:52 +00:00 [UTC]'
  );
  const kathmanduZone = new Intl.DateTimeFormat('en-US', { timeZone: 'Asia/Kathmandu' })
    .resolvedOptions()
    .timeZone;
  assert.equal(
    displayFormatter.timestampInZone('2026-07-15T06:26:52Z', 'Asia/Kathmandu'),
    `2026-07-15 12:11:52 +05:45 [${kathmanduZone}]`
  );
});

test('UTC timestamps without a suffix are still interpreted as UTC', () => {
  assert.equal(
    displayFormatter.timestampInZone('2026-07-15T06:26:52', 'Europe/Ljubljana'),
    '2026-07-15 08:26:52 +02:00 [Europe/Ljubljana]'
  );
});

test('an invalid IANA zone falls back to the browser zone', () => {
  const formatted = displayFormatter.timestampInZone('2026-07-15T06:26:52Z', 'Invalid/Zone');

  assert.equal(formatted.endsWith(`[${displayFormatter.localTimeZone}]`), true);
  assert.equal(formatted.includes('[Invalid/Zone]'), false);
});

test('relative and exact timestamps share UTC parsing and invalid-date behavior', () => {
  const now = Date.parse('2026-07-15T06:25:52Z');
  assert.equal(displayFormatter.relativeTime('2026-07-15T06:26:52', now), 'in 1m');
  assert.equal(displayFormatter.relativeTime('not-a-date', now), 'Invalid date');
});

test('strict UTC input accepts optional seconds and normalizes the wire value', () => {
  assert.deepEqual(parseUtcDateTimeInput('2028-02-29 08:26'), {
    ok: true,
    wire: '2028-02-29T08:26:00.000Z'
  });
  assert.deepEqual(parseUtcDateTimeInput('2026-07-15 08:26:52'), {
    ok: true,
    wire: '2026-07-15T08:26:52.000Z'
  });
});

test('strict UTC input rejects rollover dates and locale-dependent forms', () => {
  assert.equal(parseUtcDateTimeInput('2026-02-29 08:26').ok, false);
  assert.equal(parseUtcDateTimeInput('2026-13-01 08:26').ok, false);
  assert.equal(parseUtcDateTimeInput('2026-07-15 24:00').ok, false);
  assert.equal(parseUtcDateTimeInput('15/07/2026 08:26').ok, false);
  assert.equal(parseUtcDateTimeInput('2026-07-15T08:26:52Z').ok, false);
});

test('missing and invalid timestamps retain deterministic fallbacks', () => {
  assert.equal(displayFormatter.timestampInZone(null, 'UTC'), '');
  assert.equal(displayFormatter.timestampInZone('not-a-date', 'UTC'), 'Invalid date');
  assert.equal(displayFormatter.duration(null), '-');
  assert.equal(displayFormatter.bytes(undefined), '-');
});

test('row timestamps drop the offset and zone suffix but keep the full instant', () => {
  assert.equal(displayFormatter.rowTimestampInZone('2026-07-15T06:26:52Z', 'Europe/Ljubljana'), '2026-07-15 08:26:52');
  // The date is the zone's own, and a year of five digits keeps its seconds.
  assert.equal(displayFormatter.rowTimestampInZone('2026-07-15T20:26:52Z', 'Asia/Kathmandu'), '2026-07-16 02:11:52');
  assert.equal(displayFormatter.rowTimestampInZone('9999-12-31T23:59:59Z', 'Asia/Kathmandu'), '10000-01-01 05:44:59');
  assert.equal(displayFormatter.rowTimestampInZone('not-a-date', 'Europe/Ljubljana'), 'Invalid date');
  assert.equal(displayFormatter.rowTimestampInZone(null, 'Europe/Ljubljana'), '');
  // rowTimestamp = rowTimestampInZone in the browser zone.
  assert.equal(
    displayFormatter.rowTimestamp('2026-07-15T06:26:52Z'),
    displayFormatter.rowTimestampInZone('2026-07-15T06:26:52Z', displayFormatter.localTimeZone)
  );
});

test('a failure count at the saturation ceiling reads as a floor', () => {
  assert.equal(failureCountText(0), '0');
  assert.equal(failureCountText(32766), '32766');
  assert.equal(failureCountText(32767), '32,767+');
});

test('a failure count reads as consecutive failures', () => {
  assert.equal(consecutiveFailuresText(1), '1 consecutive failure');
  assert.equal(consecutiveFailuresText(3), '3 consecutive failures');
  assert.equal(consecutiveFailuresText(32767), '32,767+ consecutive failures');
});

test('an instant written out names its zone: Z at no offset, the offset anywhere else', () => {
  assert.equal(displayFormatter.instant('2026-07-15T06:26:52Z', 'UTC'), '2026-07-15 06:26:52Z');
  assert.equal(displayFormatter.instant('2026-07-15T06:26:52Z', 'Asia/Kathmandu'), '2026-07-15 12:11:52 +05:45');
  assert.equal(displayFormatter.instant('2026-07-15T06:26:52Z', 'America/New_York'), '2026-07-15 02:26:52 -04:00');
  // The date is the zone's own, and the offset is the instant's, not today's.
  assert.equal(displayFormatter.instant('2026-07-15T20:26:52Z', 'Asia/Kathmandu'), '2026-07-16 02:11:52 +05:45');
  assert.equal(displayFormatter.instant('2026-01-15T06:26:52Z', 'America/New_York'), '2026-01-15 01:26:52 -05:00');
  assert.equal(displayFormatter.instant('2026-01-15T06:26:52Z', 'Europe/London'), '2026-01-15 06:26:52Z');
  // A job parked at the last instant .NET holds falls in a year of five digits east of Greenwich.
  assert.equal(displayFormatter.instant('9999-12-31T23:59:59Z', 'Asia/Kathmandu'), '10000-01-01 05:44:59 +05:45');
  assert.equal(displayFormatter.instant('9999-12-31T23:59:59Z', 'UTC'), '9999-12-31 23:59:59Z');
  assert.equal(displayFormatter.instant(null, 'UTC'), '');
  assert.equal(displayFormatter.instant('not a date', 'UTC'), 'Invalid date');
});

test('a time reads as its distance from now, or written out: with its Z in UTC, without an offset in the browser zone', () => {
  const nowMs = Date.parse('2026-07-15T06:27:52Z');
  assert.equal(displayFormatter.time('2026-07-15T06:26:52Z', nowMs, 'relative'), '1m ago');
  assert.equal(displayFormatter.time('2026-07-15T06:26:52Z', nowMs, 'utc'), '2026-07-15 06:26:52Z');
  // The browser zone's own date and time, and nothing after them, whichever zone the tests run in.
  const local = displayFormatter.time('2026-07-15T06:26:52Z', nowMs, 'local');
  assert.equal(local, displayFormatter.rowTimestamp('2026-07-15T06:26:52Z'));
  assert.match(local, /^\d{4}-\d\d-\d\d \d\d:\d\d:\d\d$/);
  assert.equal(displayFormatter.time(null, nowMs, 'local'), '');
  assert.equal(displayFormatter.time('not a date', nowMs, 'local'), 'Invalid date');
  assert.equal(displayFormatter.instantZone('utc'), 'UTC');
  assert.equal(displayFormatter.instantZone('local'), displayFormatter.localTimeZone);
  assert.equal(displayFormatter.instantZone('relative'), displayFormatter.localTimeZone);
});

test('the zone note names the zone it is given', () => {
  assert.equal(displayFormatter.zoneNote(Date.parse('2026-07-15T06:27:52Z'), 'UTC'), 'Times in UTC (+00:00)');
  assert.equal(displayFormatter.zoneNote(Date.parse('2026-07-15T06:27:52Z'), 'Asia/Kabul'), 'Times in Asia/Kabul (+04:30)');
});

test('the zone note names the local zone and its offset at the given instant', () => {
  const note = displayFormatter.zoneNote(Date.parse('2026-07-15T06:26:52Z'));
  assert.match(note, new RegExp(`^Times in ${displayFormatter.localTimeZone.replace('/', '\\/')} \\([+-]\\d\\d:\\d\\d\\)$`));
});
