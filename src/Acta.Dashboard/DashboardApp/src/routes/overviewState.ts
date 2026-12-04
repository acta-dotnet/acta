import { SCHEDULE_LAG_ENVELOPE_SECONDS } from '../components/scheduleControlState.ts';
import { displayFormatter } from '../format.ts';
import { routes } from '../routes.ts';

// How far back the overview compares a value with itself, the least history it speaks from, and the least move it
// names: under ten, jobs or seconds, a value only jitters between two polls.
const WINDOW_MS = 5 * 60_000;
const MIN_SPAN_MS = 60_000;
const FLOOR = 10;

export type OverviewSample = { atMs: number; readyCount: number; oldestReadyAgeSeconds: number };

// The samples kept once `sample` joins them, oldest first: those of the five minutes before it. After a longer gap
// the new sample stands alone, so the history starts over.
export function keepSamples(samples: OverviewSample[], sample: OverviewSample): OverviewSample[] {
  return [...samples.filter((kept) => kept.atMs < sample.atMs && sample.atMs - kept.atMs <= WINDOW_MS), sample];
}

// Which way a value moved between the oldest sample kept and the newest: the arrow that takes its card's icon, and
// the words for the card's hint. The words name the span as it was, so a pause never reads as five minutes.
export function direction(
  samples: OverviewSample[],
  value: 'readyCount' | 'oldestReadyAgeSeconds',
  format: (amount: number) => string
): { icon: 'arrow-down' | 'arrow-up'; text: string } | null {
  if (samples.length < 2) return null;
  const first = samples[0];
  const last = samples[samples.length - 1];
  const delta = last[value] - first[value];
  const spanMs = last.atMs - first.atMs;
  if (spanMs < MIN_SPAN_MS || Math.abs(delta) < FLOOR) return null;
  const minutes = Math.round(spanMs / 60_000);
  return {
    icon: delta < 0 ? 'arrow-down' : 'arrow-up',
    text: `${delta < 0 ? 'Down' : 'Up'} ${format(Math.abs(delta))} in ${minutes} ${minutes === 1 ? 'minute' : 'minutes'}`
  };
}

/** What GET /overview answers: one ledger's counts, or one namespace's. */
export interface OverviewCounts {
  readyCount: number;
  oldestReadyAgeSeconds: number | null;
  executingCount: number;
  executorCapacity: number;
  failedCount: number;
  unresolvedAlertCount: number;
  unresolvedCriticalAlertCount: number;
  deadWorkerCount: number;
  staleWorkerCount: number;
  dueSoonScheduleCount: number;
  scheduleLagSeconds: number | null;
}

/** What the verdict reads of one outbox source. */
export interface OutboxLine {
  jobNamespace: string;
  backlog?: number | null;
  quarantineTotal?: number | null;
}

// Triage verdict from the overview snapshot. Workers are ephemeral, so a dead/stale worker is only a
// soft signal; the real "act now" worker problem is no capacity - due jobs sitting with nothing
// executing while the head ages.
// One relay tick moves at most this many source rows; a backlog beyond it cannot clear in the
// next tick, which is what "lagging outbox" means here. Below it, backlog is between-tick drift.
const OUTBOX_TICK_ENVELOPE = 5120;

export function buildVerdict(o: OverviewCounts | null, outboxLines: OutboxLine[], ns: string) {
  if (!o) {
    return null;
  }
  const plural = (n: number, word: string) => displayFormatter.number(n) + ' ' + word + (n === 1 ? '' : 's');
  // executorCapacity separates the two diagnoses the old proxy had to guess between: no capacity at
  // all is a deployment problem, while executors sitting idle beside a due backlog is the worse one -
  // workers are up and not claiming.
  const stalled = o.readyCount > 0 && o.executingCount === 0 && (o.oldestReadyAgeSeconds ?? 0) > 60;

  const urgent: { text: string; href?: string }[] = [];
  if (o.unresolvedCriticalAlertCount > 0) {
    urgent.push({ text: plural(o.unresolvedCriticalAlertCount, 'critical alert'), href: routes.alerts({ namespace: ns }) });
  }
  if (o.readyCount > 0 && o.executorCapacity === 0) {
    urgent.push({ text: plural(o.readyCount, 'ready job') + ' with no live workers', href: routes.workers({ namespace: ns }) });
  } else if (stalled) {
    // The stall is told by its oldest wait: the ready count also holds recurring slots not yet due. Across
    // all namespaces the idle slots may belong to workers that cannot claim the stalled namespace's jobs,
    // so only one namespace's view blames its idle slots.
    const waiting = 'oldest ready job waiting ' + displayFormatter.duration(o.oldestReadyAgeSeconds);
    urgent.push({
      text: ns
        ? waiting + ' while ' + plural(o.executorCapacity, 'executor') + ' sit idle'
        : waiting + ' with nothing executing',
      href: routes.jobs({ namespace: ns, status: 'ready' })
    });
  }

  // A dead worker is not an incident: a crashed one is gone, and one cut off by an outage turns Active
  // on its next heartbeat. Real lost capacity surfaces as the stalled backlog above, so dead workers
  // do not feed the verdict at all.
  const soft: { text: string; href?: string }[] = [];
  if ((o.oldestReadyAgeSeconds ?? 0) > 300 && !stalled) {
    soft.push({ text: 'oldest ready job waiting ' + displayFormatter.duration(o.oldestReadyAgeSeconds), href: routes.jobs({ namespace: ns, status: 'ready' }) });
  }
  // A schedule that stops firing moves nothing else on this snapshot: no job is enqueued, so ready,
  // failed and the workers all stay quiet while the verdict would otherwise read clean.
  if ((o.scheduleLagSeconds ?? 0) > SCHEDULE_LAG_ENVELOPE_SECONDS) {
    soft.push({ text: 'schedule overdue by ' + displayFormatter.duration(o.scheduleLagSeconds), href: routes.schedules({ namespace: ns }) });
  }
  if (o.failedCount > 0) soft.push({ text: plural(o.failedCount, 'failed job'), href: routes.jobs({ namespace: ns, status: 'failed' }) });
  if (o.staleWorkerCount > 0) soft.push({ text: plural(o.staleWorkerCount, 'stale worker'), href: routes.workers({ namespace: ns }) });
  if (o.unresolvedAlertCount > 0 && o.unresolvedCriticalAlertCount === 0) {
    soft.push({ text: plural(o.unresolvedAlertCount, 'unresolved alert'), href: routes.alerts({ namespace: ns }) });
  }
  for (const line of outboxLines ?? []) {
    if ((line.backlog ?? 0) > OUTBOX_TICK_ENVELOPE) {
      soft.push({ text: 'outbox lagging ' + displayFormatter.number(line.backlog ?? 0) + ' rows' + (ns ? '' : ' in ' + line.jobNamespace) });
    }
    // Quarantined rows never clear themselves: they sit in the producer's staging table until an
    // operator requeues or discards them, so any nonzero count is a standing operator task.
    if ((line.quarantineTotal ?? 0) > 0) {
      soft.push({ text: plural(line.quarantineTotal ?? 0, 'quarantined outbox row') + (ns ? '' : ' in ' + line.jobNamespace) });
    }
  }

  if (urgent.length > 0) {
    return { label: 'Action needed', tone: 'bad', reasons: urgent.concat(soft) };
  }
  if (soft.length > 0) {
    return { label: 'Degraded', tone: 'warn', reasons: soft };
  }
  // Deliberately not "Healthy": these are limited signals, so claim only the absence of visible
  // trouble, not system health.
  return { label: 'No immediate issues detected', tone: 'ok', reasons: [] };
}
