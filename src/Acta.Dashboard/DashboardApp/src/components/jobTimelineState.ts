import { eventFacts } from '../lib/eventFacts.ts';
import { sameRef } from '../lib/refs.ts';

export type TimelineCategory = 'all' | 'failure' | 'control' | 'signal' | 'schedule';

interface TimelineEvent {
  eventCode?: string | null;
  executionNumber?: number | null;
  detailsText?: string | null;
  entity?: string | null;
  entityId?: string | null;
  jobRef?: string | null;
  actor?: string | null;
}

// The failed-attempt codes: a failure that runs again, a reclaimed orphan, and the job's final failure.
const FAILURE_CODES: ReadonlySet<string> = new Set(['job.execution-failed', 'job.execution-orphaned', 'job.failed']);

export function matchesTimelineCategory(evt: TimelineEvent, category: TimelineCategory): boolean {
  const code = String(evt.eventCode ?? '').toLowerCase();
  if (category === 'all') return true;
  if (category === 'failure') return FAILURE_CODES.has(code) || code === 'job.cancelled';
  if (category === 'control') {
    return /job\.(paused|resumed|restarted|cancelled|rescheduled|reprioritized|purged)/.test(code);
  }
  if (category === 'signal') return code.startsWith('job.signal-');
  if (category === 'schedule') return code.startsWith('schedule.');
  return true;
}

export type TimelineTone = 'ok' | 'warn' | 'bad' | 'held' | 'run' | 'neutral';

export interface TimelinePresentation {
  icon: string;
  tone: TimelineTone;
  title: string;
}

/** Rail node presentation for an event: icon, tone, and a plain-verb title. The exact eventCode stays visible as a sub-line. */
export function timelinePresentation(evt: TimelineEvent): TimelinePresentation {
  const code = String(evt.eventCode ?? '').toLowerCase();
  switch (code) {
    case 'job.execution-succeeded':
      return { icon: 'check', tone: 'ok', title: 'Completed' };
    case 'job.execution-failed':
      return { icon: 'x', tone: 'bad', title: 'Execution failed' };
    case 'job.execution-orphaned':
      return { icon: 'warn', tone: 'warn', title: 'Orphaned' };
    case 'job.execution-yielded':
      // details.outcome names how the attempt yielded.
      switch (eventFacts(evt.detailsText).outcome) {
        case 'rescheduled': return { icon: 'counter-clockwise-clock', tone: 'warn', title: 'Attempt rescheduled' };
        case 'slept': return { icon: 'clock', tone: 'held', title: 'Sleeping' };
        case 'suspended': return { icon: 'clock', tone: 'held', title: 'Waiting' };
        case 'paused': return { icon: 'pause', tone: 'warn', title: 'Paused' };
        case 'cancelled': return { icon: 'x', tone: 'bad', title: 'Cancelled' };
        default: return { icon: 'minus-circle', tone: 'neutral', title: 'Attempt yielded' };
      }
    case 'job.failed':
      return { icon: 'x-circle', tone: 'bad', title: 'Job failed' };
    case 'job.rescheduled':
      return { icon: 'counter-clockwise-clock', tone: 'warn', title: 'Rescheduled' };
    case 'job.slept':
      return { icon: 'clock', tone: 'held', title: 'Sleeping' };
    case 'job.suspended':
      return { icon: 'clock', tone: 'held', title: 'Waiting' };
    case 'job.cancelled':
      return { icon: 'x', tone: 'bad', title: 'Cancelled' };
    case 'job.paused':
      return { icon: 'pause', tone: 'warn', title: 'Paused' };
    case 'job.resumed':
      return { icon: 'play', tone: 'ok', title: 'Resumed' };
    case 'job.restarted':
      return { icon: 'reload', tone: 'run', title: 'Restarted' };
    case 'job.reprioritized':
      return { icon: 'person', tone: 'held', title: 'Priority changed' };
    case 'job.purged':
      return { icon: 'x-circle', tone: 'bad', title: 'Purged' };
    case 'job.input-updated':
      return { icon: 'person', tone: 'held', title: 'Input updated' };
    case 'job.state-reset':
      return { icon: 'counter-clockwise-clock', tone: 'warn', title: 'State reset' };
    case 'job.signal-raised':
      return { icon: 'target', tone: 'run', title: 'Signal raised' };
  }
  if (code.startsWith('schedule.')) {
    return { icon: 'calendar', tone: 'held', title: humanize(code) };
  }
  return { icon: 'minus-circle', tone: 'neutral', title: humanize(code) };
}

/**
 * Who the rail's "by" line names. An action the job's own handler took, such as a state reset, records the job's ref
 * as its actor, and reads as the job rather than as its ref. The stored actor is the bare ref, the event's an address
 * on a named ledger.
 */
export function timelineActor(evt: TimelineEvent): string | null {
  if (!evt.actor) return null;
  return evt.entity === 'job' && sameRef(evt.actor, evt.jobRef) ? 'the job' : evt.actor;
}

/** A job status folded onto the shared tone classes, for the hero and lineage dots. */
export function statusTonePresentation(statusClass: string): { tone: TimelineTone; icon: string } {
  switch (statusClass) {
    case 'ok':
      return { tone: 'ok', icon: 'check' };
    case 'bad':
      return { tone: 'bad', icon: 'x' };
    case 'run':
      return { tone: 'run', icon: 'lightning-bolt' };
    case 'warn':
      return { tone: 'warn', icon: 'pause' };
    default:
      return { tone: 'neutral', icon: 'clock' };
  }
}

function humanize(code: string): string {
  const stem = code.split('.').pop() ?? code;
  const words = stem.replace(/-/g, ' ');
  return (code.startsWith('schedule.') ? 'Schedule ' + words : words.charAt(0).toUpperCase() + words.slice(1)).trim();
}

export function timelineAttemptNumbers(events: TimelineEvent[]): number[] {
  return [...new Set(events.map((evt) => evt.executionNumber ?? 0))].sort((a, b) => b - a);
}

export function failedTimelineAttempts(events: TimelineEvent[]): number[] {
  return timelineAttemptNumbers(events).filter((attempt) =>
    events.some((evt) => (evt.executionNumber ?? 0) === attempt && FAILURE_CODES.has(String(evt.eventCode ?? '').toLowerCase()))
  );
}

/**
 * A step on the steps line of the execution that began it: succeeded, or started when it has no success. A step that
 * has not succeeded is never drawn as failed: the execution's error may have come from code between steps.
 */
export interface ExecutionStep {
  name: string;
  state: 'succeeded' | 'started';
  /** The later execution that recorded the step's outcome; null when the one that began it did, or none has yet. */
  recordedIn: number | null;
  idempotencyKey: string;
}

/** The newest steps a line shows after its "+N earlier": two rows at desktop width. */
export const STEPS_LINE_CAP = 8;

/**
 * A line's steps in view: every one while expanded, else the newest up to the cap, so an unfinished last step stays
 * beside its execution's error; earlier counts those folded before them.
 */
export function stepsLineView(line: ExecutionStep[], expanded: boolean): { shown: ExecutionStep[]; earlier: number } {
  const earlier = Math.max(0, line.length - STEPS_LINE_CAP);
  return { shown: expanded || earlier === 0 ? line : line.slice(earlier), earlier };
}
