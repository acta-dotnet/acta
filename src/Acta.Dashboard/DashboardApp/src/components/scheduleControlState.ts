// Pure derivation of which ScheduleControls buttons apply to a given status. Split out so
// node --test can exercise it directly - same reason jobControlState.ts exists for JobControls.
// The server stays authoritative on legality; this only hides obviously inapplicable buttons.
export interface ScheduleControlState {
  paused: boolean;
  canPause: boolean;
  canTrigger: boolean;
  canRemove: boolean;
}

export function scheduleControlState(status: string, origin?: string): ScheduleControlState {
  return {
    paused: status === 'paused',
    // An orphaned schedule's declaration is gone, and the server answers every verb on it not-found; it refuses a
    // trigger on a paused schedule until the schedule resumes. Any other refusal (a slot that is not idle, a full
    // schedule) comes back as a Rejected warning.
    canPause: status !== 'paused' && status !== 'orphaned',
    canTrigger: status !== 'paused' && status !== 'orphaned',
    // Only runtime dynamic schedules can be hard-deleted from the dashboard; code-declared schedules
    // belong to deploys.
    canRemove: origin === 'dynamic'
  };
}

// A live schedule sits briefly past due between its due instant and the slot firing, so overdue is only
// worth reporting once it is longer than any normal fire delay. Same envelope as the oldest ready job
// rather than a second invented number.
export const SCHEDULE_LAG_ENVELOPE_SECONDS = 300;
