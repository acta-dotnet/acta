// Pure derivation of which JobControls buttons apply to a given status. Split out from
// JobControls.svelte so node --test can exercise it directly (no Svelte compiler needed) - same
// reason query.ts and lib/controlMutation.ts stay plain .ts. The server stays authoritative on
// legality; this only hides obviously inapplicable buttons.
import { TERMINAL_STATUSES } from '../format.ts';

export interface JobControlState {
  canPause: boolean;
  canResume: boolean;
  canRestart: boolean;
  canCancel: boolean;
  canCancelDescendants: boolean;
  canReschedule: boolean;
  canReprioritize: boolean;
}

export function jobControlState(status: string, descendantsMayRemain = false): JobControlState {
  const terminal = TERMINAL_STATUSES.includes(status);
  return {
    canPause: !terminal && status !== 'paused',
    canResume: status === 'paused',
    canRestart: status !== 'executing',
    canCancel: !terminal,
    // A cancel of a Cancelled job leaves the job as it is and cancels the descendants the first cancel did not reach.
    canCancelDescendants: status === 'cancelled' && descendantsMayRemain,
    // RescheduleAsync: applies to Paused/Suspended/Ready; an in-flight or terminal row is rejected.
    canReschedule: !terminal && status !== 'executing',
    // ReprioritizeAsync: any non-terminal row (including in-flight) accepts a new priority.
    canReprioritize: !terminal
  };
}
