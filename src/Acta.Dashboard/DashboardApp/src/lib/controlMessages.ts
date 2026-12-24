// Operator-facing text for a control verb's outcome. The API answers with the outcome alone (action,
// status, version); the dashboard words it here, one function per control family.

const title = (verb: string) => verb.charAt(0).toUpperCase() + verb.slice(1);

// Job verbs at jobs/{jobRef}/{verb}: pause, resume, restart, cancel, reschedule, reprioritize,
// signal, and clear-signal (DELETE jobs/{jobRef}/signals/{name}). Pause, cancel and the two signal verbs answer
// already-in-state, and the signal verbs name the reason for a refusal. cancel-descendants is the cancel a Cancelled
// job offers for its descendants. It and restart are sent with expectedVersion, so they alone answer version-conflict.
export function jobControlMessage(verb: string, action: string, reason?: string | null): string {
  switch (action) {
    case 'applied':
      return verb === 'clear-signal' ? 'Signal cleared.' : `${title(verb)} applied.`;
    case 'already-in-state':
      if (verb === 'pause') return 'The job is already paused.';
      if (verb === 'cancel') return 'The job is already cancelled.';
      if (verb === 'cancel-descendants') return 'Remaining descendants cancelled.';
      return verb === 'clear-signal' ? 'The job holds no signal by that name.' : 'The signal already holds this value.';
    case 'rejected':
      if (verb === 'clear-signal')
        return 'Clear rejected: the job has not finished. A signal clears only from a finished job or a permanent job between firings.';
      if (verb === 'signal' && reason === 'job-finished')
        return 'Signal rejected: the job has finished. Clear the signal if it holds a value, run the job again, then raise it.';
      if (verb === 'signal' && reason === 'wait-expired') return 'Signal rejected: the wait for it has expired.';
      if (verb === 'signal' && reason === 'value-differs')
        return 'Signal rejected: it already holds another value, and a signal keeps its first.';
      if (verb === 'restart')
        return 'Restart rejected: the job is executing, it is past its Strict deadline, a firing is still outstanding, an unfinished ancestor or descendant sits in its lane, its schedule is full, orphaned or removed, or its definition is retired.';
      if (verb === 'reschedule')
        return "Reschedule rejected: the job's status does not allow it, its definition is retired, or its namespace is suspended.";
      return `${title(verb)} rejected: the job's current status does not allow it.`;
    case 'version-conflict':
      if (verb === 'restart')
        return 'Nothing was restarted: the job changed after this page read it (version conflict). The page shows it as it is now.';
      return 'Nothing was cancelled: the job changed after this page read it (version conflict).';
    default:
      return 'Job not found.';
  }
}

// Whether a job verb did what its operator asked. The endpoint answers cancel-descendants for the job itself, which
// is already cancelled, and then cancels the descendants that are left, so that answer is its success.
export function jobControlSucceeded(verb: string, action: string): boolean {
  return action === 'applied' || (verb === 'cancel-descendants' && action === 'already-in-state');
}

// Schedule verbs at schedules/{ns}/{job}/{schedule}: pause, resume, trigger, and remove (DELETE on dynamic schedules).
// Pause and resume answer already-in-state: a pause until the instant it already holds, a resume of one not paused.
export function scheduleControlMessage(verb: string, action: string, reason?: string | null): string {
  switch (action) {
    case 'applied':
      return verb === 'remove' ? 'Schedule removed.' : `Schedule ${verb} applied.`;
    case 'already-in-state':
      return verb === 'pause' ? 'The schedule is already paused until then.' : 'The schedule is not paused.';
    case 'rejected':
      if (verb === 'remove') return reason ? `Schedule remove rejected: ${reason}` : 'Schedule remove rejected: code-declared schedules cannot be removed at runtime.';
      if (verb === 'pause') return 'Schedule pause rejected: the time to pause until has already passed.';
      return 'Schedule trigger rejected: its namespace is suspended, the schedule is paused or at its capacity, or its job is not idle or has a firing outstanding.';
    default:
      return 'Schedule not found.';
  }
}

// Outbox verbs at outbox/{ns}/{verb}: requeue, discard. Accepted is the success: the command is parked
// and the next relay pass applies it.
export function outboxControlMessage(verb: string, action: string): string {
  switch (action) {
    case 'accepted':
      return `Outbox ${verb} accepted; the next relay pass applies it.`;
    case 'rejected':
      return `Outbox ${verb} rejected: a pending ${verb} command is already parked for this source.`;
    default:
      return 'No outbox relay job exists for that namespace.';
  }
}

// Definition verbs: the overrides PUT and retire. Both are version-guarded, so a version conflict means
// the definition changed since it was loaded.
export function definitionControlMessage(verb: 'overrides' | 'retire', action: string): string {
  switch (action) {
    case 'applied':
      return verb === 'retire' ? 'Definition retired.' : 'Definition overrides applied.';
    case 'version-conflict':
      return verb === 'retire'
        ? 'Retire rejected: the definition changed since you loaded it (version conflict). Reload and retry.'
        : 'Definition override rejected: the definition changed since you loaded it (version conflict). Reload and retry.';
    default:
      return 'Definition not found.';
  }
}
