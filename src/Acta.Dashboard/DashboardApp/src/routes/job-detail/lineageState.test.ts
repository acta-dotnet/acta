import { test } from 'node:test';
import assert from 'node:assert/strict';
import { elapsedText, leadTone, lineageAxis, lineageProgress, lineageRows, lineageSpan, lineageTone, type LineageRow } from './lineageState.ts';
import type { JobLineageNode } from './types.ts';

const t0 = Date.parse('2026-07-14T08:00:00Z');
const at = (seconds: number) => new Date(t0 + seconds * 1000).toISOString();
const child = (name: string, status: string, created = 0, modified = created): JobLineageNode => ({
  jobRef: 'job_' + name,
  jobName: name,
  status,
  createdAtUtc: at(created),
  modifiedAtUtc: at(modified)
});
const lines = (rows: LineageRow[]) => rows.map((row) => (row.kind === 'child' ? row.child.jobName : row.children.map((one) => one.jobName).join('+')));
const all = { filter: 'all', collapse: true, selectedRef: null, limit: 8 } as const;

test('failed children lead, and the rest keep the order they came in', () => {
  const rows = lineageRows([child('a', 'executing'), child('b', 'failed'), child('c', 'ready'), child('d', 'failed')], all).rows;
  assert.deepEqual(lines(rows), ['b', 'd', 'a', 'c']);
});

test('three succeeded children are drawn as one, after the others, and two are not', () => {
  const three = [child('a', 'succeeded'), child('b', 'executing'), child('c', 'succeeded'), child('d', 'succeeded')];
  assert.deepEqual(lines(lineageRows(three, all).rows), ['b', 'a+c+d']);
  assert.deepEqual(lines(lineageRows(three.slice(0, 3), all).rows), ['a', 'b', 'c']);
  assert.deepEqual(lines(lineageRows(three, { ...all, collapse: false }).rows), ['a', 'b', 'c', 'd']);
});

test('a filter names what it shows, and draws no cluster', () => {
  const children = [child('a', 'succeeded'), child('b', 'failed'), child('c', 'suspended'), child('d', 'succeeded'), child('e', 'succeeded'), child('f', 'cancelled')];
  assert.deepEqual(lines(lineageRows(children, { ...all, filter: 'problems' }).rows), ['b']);
  assert.deepEqual(lines(lineageRows(children, { ...all, filter: 'active' }).rows), ['c']);
});

test('the selected child is a line of its own under any filter, outside the cluster and past the limit', () => {
  const children = [child('a', 'succeeded'), child('b', 'succeeded'), child('c', 'succeeded'), child('d', 'executing'), child('e', 'ready')];
  assert.deepEqual(lines(lineageRows(children, { ...all, selectedRef: 'job_b' }).rows), ['b', 'd', 'e', 'a+c']);
  assert.deepEqual(lines(lineageRows(children, { ...all, filter: 'problems', selectedRef: 'job_d' }).rows), ['d']);
  // The inspected child finished while Active was chosen: it stays among those still running.
  assert.deepEqual(lines(lineageRows(children, { ...all, filter: 'active', selectedRef: 'job_a' }).rows), ['a', 'd', 'e']);
  const cut = lineageRows(children, { ...all, collapse: false, selectedRef: 'job_e', limit: 2 });
  assert.deepEqual(lines(cut.rows), ['a', 'b', 'e']);
  assert.equal(cut.hidden, 2);
  assert.equal(lineageRows(children, { ...all, collapse: false, limit: 5 }).hidden, 0);
});

test('the progress bar gives every child a share, settled ones first, a status with no tone among them', () => {
  const children = [child('a', 'ready'), child('b', 'failed'), child('c', 'succeeded'), child('d', 'executing'), child('e', 'succeeded'), child('f', 'paused'), child('g', 'blocked')];
  assert.deepEqual(lineageProgress(children), [
    { tone: 't-ok', count: 2 },
    { tone: 't-bad', count: 1 },
    { tone: 't-run', count: 1 },
    { tone: 't-warn', count: 1 },
    { tone: 't-neutral', count: 2 }
  ]);
  assert.equal(lineageTone('idle'), 't-neutral');
});

test('the parent port takes the most pressing tone among the lines', () => {
  const rows = (...statuses: string[]) => lineageRows(statuses.map((status, index) => child('c' + index, status)), all).rows;
  assert.equal(leadTone(rows('succeeded', 'executing', 'failed')), 't-bad');
  assert.equal(leadTone(rows('succeeded', 'executing', 'suspended')), 't-warn');
  assert.equal(leadTone(rows('ready', 'executing')), 't-run');
  assert.equal(leadTone(rows('succeeded', 'succeeded', 'succeeded')), 't-ok');
});

test('a finished child spans its own stamps, as a share of the whole', () => {
  const parent = child('parent', 'succeeded', 0, 4);
  const one = child('one', 'succeeded', 1, 3);
  const axis = lineageAxis([parent, one], t0 + 60_000);
  assert.deepEqual(axis, { start: t0, end: t0 + 4000 });
  assert.deepEqual(lineageSpan([one], axis), { left: 25, width: 50, elapsedMs: 2000 });
});

test('a child that has not finished runs to the end of the axis, which is now', () => {
  const parent = child('parent', 'suspended', 0, 1);
  const live = child('live', 'executing', 2, 2);
  const axis = lineageAxis([parent, live], t0 + 8000);
  assert.equal(axis.end, t0 + 8000);
  assert.deepEqual(lineageSpan([live], axis), { left: 25, width: 75, elapsedMs: 6000 });
});

test('a browser clock behind the server never ends a live bar before a stamp in view', () => {
  const parent = child('parent', 'suspended', 0, 5);
  const live = child('live', 'executing', 1, 1);
  const axis = lineageAxis([parent, live], t0 - 30_000);
  assert.equal(axis.end, t0 + 5000);
  assert.equal(lineageSpan([live], axis).elapsedMs, 4000);
});

test('a group spans from its first start to its last end, and jobs of one instant divide by nothing', () => {
  const axis = lineageAxis([child('parent', 'succeeded', 0, 10), child('a', 'succeeded', 2, 4), child('b', 'succeeded', 3, 7)], t0);
  assert.deepEqual(lineageSpan([child('a', 'succeeded', 2, 4), child('b', 'succeeded', 3, 7)], axis), { left: 20, width: 50, elapsedMs: 5000 });
  const instant = [child('only', 'succeeded', 0, 0)];
  assert.deepEqual(lineageSpan(instant, lineageAxis(instant, t0)), { left: 0, width: 0, elapsedMs: 0 });
});

test('elapsed time is written in two figures', () => {
  assert.equal(elapsedText(617), '620 ms');
  assert.equal(elapsedText(4016), '4 s');
  assert.equal(elapsedText(1234), '1.2 s');
  assert.equal(elapsedText(0), '<1 ms');
  assert.equal(elapsedText(-5), '<1 ms');
  assert.equal(elapsedText(134_000), '2m 10s');
});
