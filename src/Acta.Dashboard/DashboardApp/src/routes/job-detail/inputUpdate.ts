// Pure update-input state logic, kept out of the panel component so node --test can exercise it
// without the Svelte runtime (same split the rest of job-detail/*.ts uses).

import { jsonError, jsonPayload, type RawJson } from '../../lib/rawJson.ts';

// An executing job is in flight: the backend rejects an input update for it with 409, so the panel
// hides the editor rather than inviting a guaranteed rejection.
export function inputUpdatable(status: string): boolean {
  return status !== 'executing';
}

// Builds the update body from the draft: the JSON text travels verbatim in the payload envelope
// (lib/rawJson.ts), and a bad parse returns the message so the panel surfaces it without sending. A
// literal null parses fine but the backend reads it as no json member, so block it here with a clear
// message rather than let the PUT come back a misleading 400. Only json inputs are editable.
export function updateBody(text: string): { body: { input: RawJson } } | { error: string } {
  const error = jsonError(text);
  if (error) return { error };
  if (text.trim() === 'null') return { error: 'A null input cannot be stored.' };
  return { body: { input: jsonPayload(text) } };
}

export interface UpdateMessage {
  text: string;
  kind: 'ok' | 'warn' | 'bad';
}

// Maps the JobControlResponse outcome to the operator-facing banner. A rejection with a status is the
// in-flight 409; one without is a job with no input to update; a version conflict is the job having moved
// on since the edited input was read; not-found means the job vanished between load and save.
export function updateOutcomeMessage(action: string, status: string | null): UpdateMessage {
  switch (action) {
    case 'applied':
      return { text: 'Input updated. The job runs with the new input on its next attempt. Steps already recorded keep their results.', kind: 'ok' };
    case 'rejected':
      return {
        text:
          status === null
            ? 'Input rejected: the job has no input to update.'
            : 'Input rejected: the job is in flight and cannot be updated right now.',
        kind: 'warn'
      };
    case 'version-conflict':
      return {
        text: 'Input update rejected: the job changed since its input was read (version conflict). Your draft is kept; cancel and edit again to start from the current input.',
        kind: 'warn'
      };
    default:
      return { text: 'Job not found.', kind: 'bad' };
  }
}
