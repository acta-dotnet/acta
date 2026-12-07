import { test } from 'node:test';
import assert from 'node:assert/strict';
import { computeVirtualWindow, renderedVirtualRows } from './virtualRows.ts';

test('virtual rows discard stale indices before computing row keys', () => {
  const keyed: unknown[] = [];
  const rows = renderedVirtualRows(
    [
      { index: 1, start: 40, end: 80 },
      { index: 125, start: 5000, end: 5040 }
    ],
    [{ id: 'a' }, { id: 'b' }],
    (item) => {
      keyed.push(item);
      return item.id;
    }
  );

  assert.deepEqual(rows, [
    {
      item: { id: 'b' },
      key: 'b',
      virtualRow: { index: 1, start: 40, end: 80 }
    }
  ]);
  assert.deepEqual(keyed, [{ id: 'b' }]);
});

test('computeVirtualWindow returns empty for zero count or non-positive row height', () => {
  assert.deepEqual(computeVirtualWindow(0, 44, 0, 600, 12), []);
  assert.deepEqual(computeVirtualWindow(150, 0, 0, 600, 12), []);
});

test('computeVirtualWindow preserves exact spacer totals across row heights', () => {
  const count = 150;
  for (const rowHeight of [44, 38, 32]) {
    const rows = computeVirtualWindow(count, rowHeight, 3300, 600, 12);
    assert.ok(rows.length > 0);
    const padTopRows = rows[0].start / rowHeight;
    const padBottomRows = (count * rowHeight - rows[rows.length - 1].end) / rowHeight;
    assert.equal(padTopRows, rows[0].index);
    assert.equal(padTopRows + rows.length + padBottomRows, count);
    assert.ok(padTopRows > 0 && padBottomRows > 0);
  }
});

test('computeVirtualWindow clamps scroll offset past end and falls back when viewport is zero', () => {
  const initial = computeVirtualWindow(150, 44, 0, 0, 12);
  assert.equal(initial[0].index, 0);
  assert.ok(initial.length > 12 && initial.length < 150);

  const clamped = computeVirtualWindow(150, 32, 99999, 600, 12);
  assert.equal(clamped[clamped.length - 1].index, 149);
});
