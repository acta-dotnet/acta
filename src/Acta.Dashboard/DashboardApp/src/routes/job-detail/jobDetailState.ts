import { compareEventIds, type EventItem, type JobScheduleView } from '../../api.ts';
import { displayFormatter } from '../../format.ts';
import { eventFacts } from '../../lib/eventFacts.ts';
import { sameRef } from '../../lib/refs.ts';
import type { JobExplanation, JobLineageNode, JobDetail, JobWorker } from './types.ts';

/** The job's execution number as the page header reads it: it counts every run of the handler, each resume after a wait and each firing included, so it names an execution, not a try. */
export function executionLabel(job: Pick<JobDetail, 'kind' | 'executionNumber'>): string {
  const count = displayFormatter.number(job.executionNumber);
  if (job.kind !== 'permanent') return 'execution ' + count;
  return count + (job.executionNumber === 1 ? ' execution' : ' executions');
}

interface ScheduleInstant {
  schedule: JobScheduleView;
  atUtc: string;
  /** The schedule's occurrence or pause end is already past, so its misfire policy decides what it fires next. */
  overdue?: boolean;
}

/**
 * When an idle permanent job's schedules next fire it. `fires` is the soonest firing the page knows: an active
 * schedule's next occurrence still ahead, or a paused one's when its timed pause ends by then. A pause that ends after
 * its occurrence, or an occurrence already past, leaves the missed ones to the misfire policy, which the view does not
 * carry, so what that schedule fires is unknown; `resumes` is the soonest such schedule, at its pause's end or, overdue,
 * at its occurrence, when it comes before `fires`, as it may fire first. Null when no schedule will fire the job, and
 * undefined when the schedules are a first page, which could miss a sooner one.
 */
export function nextFiring(
  schedules: readonly JobScheduleView[],
  total: number | null,
  nowMs: number = Date.now()
): { fires: ScheduleInstant | null; resumes: ScheduleInstant | null } | null | undefined {
  if (total !== null && total > schedules.length) return undefined;
  const sooner = (atUtc: string, than: ScheduleInstant | null) => !than || Date.parse(atUtc) < Date.parse(than.atUtc);
  let fires: ScheduleInstant | null = null;
  let resumes: ScheduleInstant | null = null;
  for (const schedule of schedules) {
    const next = schedule.nextOccurrenceAtUtc;
    const until = schedule.status === 'paused' ? schedule.pausedUntilUtc : null;
    if (!next || (schedule.status !== 'active' && !until)) continue;
    // The instant the scheduler next looks at it: the pause's end when that comes after the occurrence.
    const evaluated = until && Date.parse(until) > Date.parse(next) ? until : next;
    if (evaluated === next && Date.parse(next) > nowMs) {
      if (sooner(next, fires)) fires = { schedule, atUtc: next };
    } else if (sooner(evaluated, resumes)) {
      resumes = { schedule, atUtc: evaluated, overdue: Date.parse(evaluated) <= nowMs };
    }
  }
  if (resumes && fires && !sooner(resumes.atUtc, fires)) resumes = null;
  return fires || resumes ? { fires, resumes } : null;
}

function newestFirst(events: readonly EventItem[]): EventItem[] {
  return [...events].sort(
    (a, b) =>
      new Date(b.createdAtUtc).getTime() - new Date(a.createdAtUtc).getTime() ||
      (b.executionNumber ?? 0) - (a.executionNumber ?? 0) ||
      compareEventIds(b.eventId, a.eventId)
  );
}

/** The event's message, else the reason in its details. */
function eventReasonText(event: EventItem): string | null {
  return event.message ?? eventFacts(event.detailsText).reason ?? null;
}

/** Merge the independently polled newest page with immutable pages accumulated by the history feed. */
export function mergeJobEvents(head: readonly EventItem[], historyPages: readonly (readonly EventItem[])[]): EventItem[] {
  const seen = new Set<string>();
  const merged: EventItem[] = [];
  for (const event of [...head, ...historyPages.flat()]) {
    if (seen.has(event.eventId)) continue;
    seen.add(event.eventId);
    merged.push(event);
  }
  return merged;
}

/** The workers that can claim a ready job: active ones the server does not judge stale. A draining worker claims none. */
export function claimingWorkerCount(workers: readonly Pick<JobWorker, 'status' | 'stale'>[]): number {
  return workers.filter((worker) => worker.status === 'active' && !worker.stale).length;
}

export function childRollup(children: readonly JobLineageNode[]): [string, number][] {
  const counts = new Map<string, number>();
  for (const child of children) counts.set(child.status, (counts.get(child.status) ?? 0) + 1);
  return [...counts.entries()].sort(([aStatus, aCount], [bStatus, bCount]) => bCount - aCount || aStatus.localeCompare(bStatus));
}

/** The child checkpoint's name the framework writes on the parent: `sys.child.` and the child's ref as 32 hex digits. */
const childLatchPrefix = 'sys.child.';

/**
 * How an active durable wait reads on a job panel: the word for its kind, plus the part worth setting
 * in monospace. Mirrors the server explainer's phrasing so `jobs explain` and the dashboard describe
 * the same wait the same way. A child the parent gave no name arrives under the framework's key,
 * so `sys.child.0193...` reads as `child job_0193...`, the child's ref: the one the wait gives, an
 * address on a named ledger, else the bare one the key spells.
 */
export function activeWaitLabel(kind: string, name: string, childJobRef?: string | null): { kind: string; name: string } {
  switch (kind.toLowerCase()) {
    case 'signal':
      return { kind: 'signal', name };
    case 'timer':
      return { kind: 'timer', name };
    case 'child':
      return { kind: 'child', name: name.startsWith(childLatchPrefix) ? childJobRef ?? `job_${name.slice(childLatchPrefix.length)}` : name };
    default:
      // An unrecognized kind says its own name rather than borrowing another's. The panels previously
      // asked only "is it a signal?" and called everything else a timer, which is how a parent parked
      // on a child came to read as waiting on one.
      return { kind: kind.toLowerCase(), name };
  }
}

/**
 * A payload format's name from its id, as the server's JobPayloadFormat.ForId(id).Name prints it: none, the built-in
 * json and bytes, and custom-N for an application's own, whose registered name only the host knows.
 */
export function payloadFormatLabel(id: number): string {
  return ({ 0: 'none', 1: 'json', 2: 'bytes' } as Record<number, string>)[id] ?? `custom-${id}`;
}

export function buildIncidentSummary(
  job: JobDetail,
  explanation: JobExplanation | null,
  events: readonly EventItem[],
  dashboardUrl: string
): string {
  const lines = [
    `Acta incident: ${job.jobRef}`,
    `Job: ${job.jobNamespace} / ${job.jobName}`,
    `Status: ${job.status}`,
    `Created: ${job.createdAtUtc}`,
    `Modified: ${job.modifiedAtUtc}`
  ];
  if (explanation?.headline) lines.push(`Explain: ${explanation.headline}`);
  if (explanation?.reason) lines.push(`Reason: ${explanation.reason}`);
  if (explanation?.activeWait) {
    const { kind, name, childJobRef } = explanation.activeWait;
    const wait = activeWaitLabel(kind, name, childJobRef);
    lines.push(`Active wait: ${wait.kind} ${wait.name}${childJobRef && !sameRef(childJobRef, wait.name) ? ` (${childJobRef})` : ''}`);
  }
  if (explanation?.lease) {
    const { workerRef, workerVersion } = explanation.lease;
    const worker = workerRef ? (workerVersion ? `${workerRef} (version ${workerVersion})` : workerRef) : '(purged)';
    lines.push(`Lease: worker ${worker}, expires ${explanation.lease.expiresAtUtc ?? 'unknown'}, expired=${explanation.lease.expired}`);
  }

  const latest = newestFirst(events).slice(0, 5);
  if (latest.length > 0) {
    lines.push('Latest events:');
    for (const event of latest) {
      const reason = eventReasonText(event);
      lines.push(`- ${event.createdAtUtc} ${event.eventCode}${reason ? `: ${reason}` : ''}`);
    }
  }
  lines.push(`Dashboard: ${dashboardUrl}`);
  return lines.join('\n');
}
