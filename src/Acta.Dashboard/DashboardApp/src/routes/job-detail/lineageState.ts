import { displayFormatter, statusClass, TERMINAL_STATUSES } from '../../format.ts';
import { sameRef } from '../../lib/refs.ts';
import type { JobLineageNode } from './types.ts';

export type LineageFilter = 'all' | 'problems' | 'active';

/** One line of a lineage view: a child, or the succeeded children drawn as one. */
export type LineageRow = { kind: 'child'; child: JobLineageNode } | { kind: 'cluster'; children: JobLineageNode[] };

/** The fewest succeeded children worth drawing as one. */
export const CLUSTER_FROM = 3;

/** The shared tone class a status takes; a status with no tone, such as ready, takes the neutral one. */
export function lineageTone(status: string): string {
  return 't-' + (statusClass(status) || 'neutral');
}

export function isActiveChild(child: JobLineageNode): boolean {
  return !TERMINAL_STATUSES.includes(child.status);
}

/** What each filter keeps. */
export const LINEAGE_FILTERS: Record<LineageFilter, (child: JobLineageNode) => boolean> = {
  all: () => true,
  problems: (child) => child.status === 'failed',
  active: isActiveChild
};

/**
 * The lines a lineage view draws, failed children first. The selected child is always a line of its own: no filter
 * hides it, no cluster takes it and the limit does not cut it, since its inspector stays open while its status moves.
 * `hidden` counts the lines past the limit.
 */
export function lineageRows(
  children: readonly JobLineageNode[],
  options: { filter: LineageFilter; collapse: boolean; selectedRef: string | null; limit: number }
): { rows: LineageRow[]; hidden: number } {
  const selected = (child: JobLineageNode) => sameRef(child.jobRef, options.selectedRef);
  const shown = [...children]
    .sort((a, b) => Number(b.status === 'failed') - Number(a.status === 'failed'))
    .filter((child) => selected(child) || LINEAGE_FILTERS[options.filter](child));
  const clustering =
    options.collapse && options.filter === 'all' && children.filter((child) => child.status === 'succeeded').length >= CLUSTER_FROM;
  const clustered = clustering ? shown.filter((child) => child.status === 'succeeded' && !selected(child)) : [];
  const rows: LineageRow[] = shown.filter((child) => !clustered.includes(child)).map((child) => ({ kind: 'child', child }));
  if (clustered.length) rows.push({ kind: 'cluster', children: clustered });
  const kept = rows.filter((row, index) => index < options.limit || (row.kind === 'child' && selected(row.child)));
  return { rows: kept, hidden: rows.length - kept.length };
}

/** The tones of the progress bar, settled children first, each with the count that is its share of the bar. */
export function lineageProgress(children: readonly JobLineageNode[]): { tone: string; count: number }[] {
  return ['t-ok', 't-bad', 't-run', 't-warn', 't-neutral']
    .map((tone) => ({ tone, count: children.filter((child) => lineageTone(child.status) === tone).length }))
    .filter((segment) => segment.count > 0);
}

/** The tone of the port where every wire leaves the parent: the most pressing among its children's. */
export function leadTone(rows: readonly LineageRow[]): string {
  const tones = rows.map((row) => (row.kind === 'child' ? lineageTone(row.child.status) : 't-ok'));
  return ['t-bad', 't-warn', 't-run', 't-neutral', 't-ok'].find((tone) => tones.includes(tone)) ?? 't-neutral';
}

/**
 * The instants a waterfall spans. A job that has not finished runs to the axis' end, which is this browser's clock
 * unless a stamp in view is later: the server's clock and the browser's need not agree.
 */
export function lineageAxis(jobs: readonly JobLineageNode[], now: number): { start: number; end: number } {
  const stamps = jobs.flatMap((job) => [Date.parse(job.createdAtUtc), Date.parse(job.modifiedAtUtc)]);
  return { start: Math.min(...stamps), end: Math.max(...stamps, ...(jobs.some(isActiveChild) ? [now] : [])) };
}

/** Where a bar lies on the axis, in percent, and how long it has run. */
export function lineageSpan(jobs: readonly JobLineageNode[], axis: { start: number; end: number }): { left: number; width: number; elapsedMs: number } {
  const start = Math.min(...jobs.map((job) => Date.parse(job.createdAtUtc)));
  const end = jobs.some(isActiveChild) ? axis.end : Math.max(...jobs.map((job) => Date.parse(job.modifiedAtUtc)));
  const whole = Math.max(1, axis.end - axis.start);
  return { left: ((start - axis.start) / whole) * 100, width: ((end - start) / whole) * 100, elapsedMs: end - start };
}

/** A span's length as the page writes a duration, cut to two figures as the server cuts its own. */
export function elapsedText(milliseconds: number): string {
  return displayFormatter.durationMs(Number(Math.max(0, milliseconds).toPrecision(2)));
}
