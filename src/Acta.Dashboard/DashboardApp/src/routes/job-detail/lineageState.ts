import { displayFormatter, statusClass, TERMINAL_STATUSES } from '../../format.ts';
import { sameRef } from '../../lib/refs.ts';
import type { JobLineage, JobLineageNode } from './types.ts';

export type LineageFilter = 'all' | 'problems' | 'active';

/** One line of a lineage view: a child, the succeeded children drawn as one, or the children past the line limit drawn as one. */
export type LineageRow = { kind: 'child'; child: JobLineageNode } | { kind: 'cluster' | 'more'; children: JobLineageNode[] };

/** One generation of a lineage view: the lines drawn for a job's children, and the one among them that is selected. */
export type LineageColumn = {
  /** The job whose children these are: this job, or the child selected in the column before. */
  parent: JobLineageNode;
  /** How many children the read lists, ending in a plus sign where the read was capped. */
  count: string;
  rows: LineageRow[];
  selectedRef: string | null;
};

/** The fewest succeeded children worth drawing as one. */
export const CLUSTER_FROM = 3;

/** The most ancestors a diagram draws, the nearest ones. */
export const ANCESTORS_DRAWN = 3;

/** The shared tone class a status takes; a status with no tone, such as ready, takes the neutral one. */
export function lineageTone(status: string): string {
  return 't-' + (statusClass(status) || 'neutral');
}

export function isActiveChild(child: JobLineageNode): boolean {
  return !TERMINAL_STATUSES.includes(child.status);
}

/**
 * Whether a job may have a descendant that has not finished: an active child, a child with children of its own,
 * whose statuses the read does not carry, or more children than the read lists.
 */
export function descendantsMayRemain(lineage: JobLineage | null): boolean {
  return !!lineage && (lineage.childrenHasMore || lineage.children.some((child) => child.hasChildren || isActiveChild(child)));
}

/** The name a job goes by in a lineage: the one its parent gave it, or its job name. */
export function lineageName(job: JobLineageNode): string {
  return job.childName ?? job.jobName;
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
 * The lines past the limit are drawn as one that counts their children; a single line past it is drawn as itself.
 */
export function lineageRows(
  children: readonly JobLineageNode[],
  options: { filter: LineageFilter; collapse: boolean; selectedRef: string | null; limit: number }
): LineageRow[] {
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
  if (rows.length - kept.length < 2) return rows;
  return [...kept, { kind: 'more', children: rows.filter((row) => !kept.includes(row)).flatMap(rowJobs) }];
}

/** The jobs a line stands for. */
export function rowJobs(row: LineageRow): JobLineageNode[] {
  return row.kind === 'child' ? [row.child] : row.children;
}

/** A line's key among the lines of its column. */
export function rowKey(row: LineageRow): string {
  return row.kind === 'child' ? row.child.jobRef : row.kind;
}

/** The tone of a line and of the wire that enters it. A cluster's children all succeeded; the lines past the limit share no tone. */
export function rowTone(row: LineageRow): string {
  return row.kind === 'child' ? lineageTone(row.child.status) : row.kind === 'cluster' ? 't-ok' : 't-neutral';
}

/** What a column is called: this job's by what it holds, one a selection opened by the child whose children it holds. */
export function columnLabel(column: LineageColumn, depth: number): string {
  return depth ? 'Children of ' + lineageName(column.parent) : 'Children';
}

/** The child of the deepest column that has one selected: the one the inspector shows. */
export function inspectedRef(columns: readonly LineageColumn[]): string | null {
  return columns.filter((column) => column.selectedRef).at(-1)?.selectedRef ?? null;
}

/**
 * The ancestors a diagram draws, farthest first, each under its heading: the nearest is the parent, and the first of
 * a list that goes no further is the root. `earlier` counts the ones not drawn, ending in a plus sign where the read
 * was capped.
 */
export function lineageAncestors(
  ancestors: readonly JobLineageNode[],
  hasMore: boolean
): { drawn: { job: JobLineageNode; heading: string }[]; earlier: string | null } {
  const drawn = ancestors.slice(-ANCESTORS_DRAWN);
  const before = ancestors.length - drawn.length;
  const heading = (index: number) => (index === drawn.length - 1 ? 'Parent' : index === 0 && !before && !hasMore ? 'Root' : 'Ancestor');
  return { drawn: drawn.map((job, index) => ({ job, heading: heading(index) })), earlier: before ? before + (hasMore ? '+' : '') : null };
}

/** The tones of the progress bar, settled children first, each with the count that is its share of the bar. */
export function lineageProgress(children: readonly JobLineageNode[]): { tone: string; count: number }[] {
  return ['t-ok', 't-bad', 't-run', 't-warn', 't-neutral']
    .map((tone) => ({ tone, count: children.filter((child) => lineageTone(child.status) === tone).length }))
    .filter((segment) => segment.count > 0);
}

/** The tone of the port where the wires to a column leave: the most pressing among its lines'. */
export function leadTone(rows: readonly LineageRow[]): string {
  const tones = rows.map(rowTone);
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

/** How long a job has run: the time a settled job took, or the time an active one has been going at `now`. */
export function lineageElapsed(job: JobLineageNode, now: number): string {
  return elapsedText((isActiveChild(job) ? now : Date.parse(job.modifiedAtUtc)) - Date.parse(job.createdAtUtc));
}
