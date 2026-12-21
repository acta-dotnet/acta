import { test } from 'node:test';
import assert from 'node:assert/strict';
import {
  columnLabel,
  descendantsMayRemain,
  elapsedText,
  inspectedRef,
  leadTone,
  lineageAncestors,
  lineageAxis,
  lineageElapsed,
  lineageProgress,
  lineageRows,
  lineageSpan,
  lineageTone,
  rowTone,
  type LineageColumn,
  type LineageRow
} from './lineageState.ts';
import type { JobLineage, JobLineageNode } from './types.ts';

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
  const rows = lineageRows([child('a', 'executing'), child('b', 'failed'), child('c', 'ready'), child('d', 'failed')], all);
  assert.deepEqual(lines(rows), ['b', 'd', 'a', 'c']);
});

test('three succeeded children are drawn as one, after the others, and two are not', () => {
  const three = [child('a', 'succeeded'), child('b', 'executing'), child('c', 'succeeded'), child('d', 'succeeded')];
  assert.deepEqual(lines(lineageRows(three, all)), ['b', 'a+c+d']);
  assert.deepEqual(lines(lineageRows(three.slice(0, 3), all)), ['a', 'b', 'c']);
  assert.deepEqual(lines(lineageRows(three, { ...all, collapse: false })), ['a', 'b', 'c', 'd']);
});

test('a filter names what it shows, and draws no cluster', () => {
  const children = [child('a', 'succeeded'), child('b', 'failed'), child('c', 'suspended'), child('d', 'succeeded'), child('e', 'succeeded'), child('f', 'cancelled')];
  assert.deepEqual(lines(lineageRows(children, { ...all, filter: 'problems' })), ['b']);
  assert.deepEqual(lines(lineageRows(children, { ...all, filter: 'active' })), ['c']);
});

test('the selected child is a line of its own under any filter, outside the cluster and past the limit', () => {
  const children = [child('a', 'succeeded'), child('b', 'succeeded'), child('c', 'succeeded'), child('d', 'executing'), child('e', 'ready')];
  assert.deepEqual(lines(lineageRows(children, { ...all, selectedRef: 'job_b' })), ['b', 'd', 'e', 'a+c']);
  assert.deepEqual(lines(lineageRows(children, { ...all, filter: 'problems', selectedRef: 'job_d' })), ['d']);
  // The inspected child finished while Active was chosen: it stays among those still running.
  assert.deepEqual(lines(lineageRows(children, { ...all, filter: 'active', selectedRef: 'job_a' })), ['a', 'd', 'e']);
  assert.deepEqual(lines(lineageRows(children, { ...all, collapse: false, selectedRef: 'job_e', limit: 2 })), ['a', 'b', 'e', 'c+d']);
});

test('the lines past the limit are drawn as one that holds their children, a cluster\'s among them, and one line past it as itself', () => {
  const children = [child('a', 'succeeded'), child('b', 'executing'), child('c', 'succeeded'), child('d', 'ready'), child('e', 'succeeded'), child('f', 'suspended')];
  const cut = lineageRows(children, { ...all, limit: 1 });
  assert.deepEqual(lines(cut), ['b', 'd+f+a+c+e']);
  assert.deepEqual(cut.map((row) => row.kind), ['child', 'more']);
  assert.deepEqual(cut.map(rowTone), ['t-run', 't-neutral']);
  // Three lines and the cluster: a limit of three leaves one line over, which is drawn.
  assert.deepEqual(lines(lineageRows(children, { ...all, limit: 3 })), ['b', 'd', 'f', 'a+c+e']);
  assert.deepEqual(lines(lineageRows(children, { ...all, limit: 4 })), ['b', 'd', 'f', 'a+c+e']);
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

test('the port wires leave from takes the most pressing tone among the lines', () => {
  const rows = (...statuses: string[]) => lineageRows(statuses.map((status, index) => child('c' + index, status)), all);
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

test('a diagram draws the three nearest ancestors under their headings and counts the earlier ones', () => {
  const chain = ['a', 'b', 'c', 'd', 'e'].map((name) => child(name, 'suspended'));
  const headed = (count: number, hasMore = false) => {
    const line = lineageAncestors(chain.slice(0, count), hasMore);
    return [line.drawn.map((one) => one.heading + ' ' + one.job.jobName), line.earlier];
  };
  assert.deepEqual(headed(0), [[], null]);
  // A lone ancestor is the parent, the root though it is.
  assert.deepEqual(headed(1), [['Parent a'], null]);
  assert.deepEqual(headed(3), [['Root a', 'Ancestor b', 'Parent c'], null]);
  // The farthest one drawn has ancestors of its own, so it is not the root.
  assert.deepEqual(headed(4), [['Ancestor b', 'Ancestor c', 'Parent d'], '1']);
  assert.deepEqual(headed(5, true), [['Ancestor c', 'Ancestor d', 'Parent e'], '2+']);
});

test('a column is named for the child that opened it, by the name its parent gave it, and the deepest selection is the one inspected', () => {
  const column = (parent: JobLineageNode, selectedRef: string | null): LineageColumn => ({ parent, count: '1', rows: [], selectedRef });
  const named = { ...child('typeset-pdf', 'suspended'), childName: 'typeset' };
  assert.equal(columnLabel(column(child('publish', 'suspended'), null), 0), 'Children');
  assert.equal(columnLabel(column(named, null), 1), 'Children of typeset');
  assert.equal(columnLabel(column(child('typeset-pdf', 'suspended'), null), 2), 'Children of typeset-pdf');
  assert.equal(inspectedRef([column(named, 'job_a'), column(named, 'job_b'), column(named, null)]), 'job_b');
  assert.equal(inspectedRef([column(named, null)]), null);
});

test('a capsule writes the time a settled job took, and the time an active one has been going', () => {
  assert.equal(lineageElapsed(child('done', 'succeeded', 1, 2.2), t0 + 60_000), '1.2 s');
  assert.equal(lineageElapsed(child('live', 'executing', 1, 1), t0 + 8500), '7.5 s');
  // A browser clock behind the server's writes no negative time.
  assert.equal(lineageElapsed(child('ahead', 'executing', 5, 5), t0), '<1 ms');
});

test('a descendant may remain behind an active child, a child with children of its own, or a capped list of children', () => {
  const lineage = (children: JobLineageNode[], childrenHasMore = false): JobLineage => ({
    ancestors: [],
    ancestorsHasMore: false,
    job: child('parent', 'cancelled'),
    steps: [],
    stepsHasMore: false,
    activeWait: null,
    children,
    childrenHasMore
  });
  const finished = [child('a', 'cancelled'), child('b', 'succeeded'), child('c', 'failed')];

  assert.equal(descendantsMayRemain(null), false);
  assert.equal(descendantsMayRemain(lineage([])), false);
  assert.equal(descendantsMayRemain(lineage(finished)), false);
  assert.equal(descendantsMayRemain(lineage([...finished, child('d', 'ready')])), true);
  assert.equal(descendantsMayRemain(lineage([...finished, { ...child('d', 'cancelled'), hasChildren: true }])), true);
  assert.equal(descendantsMayRemain(lineage(finished, true)), true);
});
