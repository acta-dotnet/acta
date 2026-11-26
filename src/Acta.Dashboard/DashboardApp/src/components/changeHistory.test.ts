// Run with Node's built-in test runner (see "npm test").
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { mergeHistory, type HistoryEvent } from './changeHistory.ts';

function event(eventId: string, createdAtUtc: string): HistoryEvent {
  return { eventId, eventCode: 'namespace.suspended', createdAtUtc, message: null, actor: 'marko', detailsText: null };
}

test('mergeHistory: merges pages newest-first and breaks timestamp ties by event id', () => {
  const merged = mergeHistory([
    [event('1', '2026-07-01T00:00:00Z'), event('3', '2026-07-03T00:00:00Z')],
    [event('2', '2026-07-03T00:00:00Z')]
  ]);

  assert.deepEqual(merged.map((e) => e.eventId), ['3', '2', '1']);
});

test('mergeHistory: breaks a tie by the id the digits spell, past 2^53 and across a change of length', () => {
  const at = '2026-07-03T00:00:00Z';
  // As numbers the two ids past 2^53 are one value.
  const merged = mergeHistory([[event('9007199254740992', at), event('99', at), event('9007199254740993', at), event('100', at)]]);

  assert.deepEqual(merged.map((e) => e.eventId), ['9007199254740993', '9007199254740992', '100', '99']);
});

test('mergeHistory: dedupes by event id across pages', () => {
  assert.equal(mergeHistory([[event('1', '2026-07-01T00:00:00Z')], [event('1', '2026-07-01T00:00:00Z')]]).length, 1);
});

test('mergeHistory: caps the merged list at the limit', () => {
  const page = Array.from({ length: 30 }, (_, i) => event(String(i + 1), `2026-07-01T00:00:${String(i).padStart(2, '0')}Z`));

  assert.equal(mergeHistory([page], 20).length, 20);
});
