import { test } from 'node:test';
import assert from 'node:assert/strict';
import { definitionControlMessage, jobControlMessage, jobControlSucceeded, outboxControlMessage, scheduleControlMessage } from './controlMessages.ts';

test('job verbs name the verb on apply and on a status rejection', () => {
  assert.equal(jobControlMessage('pause', 'applied'), 'Pause applied.');
  assert.equal(jobControlMessage('cancel', 'rejected'), "Cancel rejected: the job's current status does not allow it.");
  assert.equal(jobControlMessage('pause', 'not-found'), 'Job not found.');
});

test('a pause of a paused job and a cancel of a cancelled job say the job already is', () => {
  assert.equal(jobControlMessage('pause', 'already-in-state'), 'The job is already paused.');
  assert.equal(jobControlMessage('cancel', 'already-in-state'), 'The job is already cancelled.');
});

test("the cancel of a cancelled job's descendants reads already-in-state as done, and a conflict as nothing cancelled", () => {
  assert.equal(jobControlMessage('cancel-descendants', 'already-in-state'), 'Remaining descendants cancelled.');
  assert.equal(jobControlSucceeded('cancel-descendants', 'already-in-state'), true);
  assert.equal(jobControlMessage('cancel-descendants', 'version-conflict'), 'Nothing was cancelled: the job changed after this page read it (version conflict).');
  assert.equal(jobControlSucceeded('cancel-descendants', 'version-conflict'), false);
  // Every other verb succeeds only when it applied: a cancel of a job already cancelled did not cancel it.
  assert.equal(jobControlSucceeded('cancel', 'applied'), true);
  assert.equal(jobControlSucceeded('cancel', 'already-in-state'), false);
});

test('a restart reads a conflict as nothing restarted', () => {
  assert.equal(jobControlMessage('restart', 'version-conflict'), 'Nothing was restarted: the job changed after this page read it (version conflict). The page shows it as it is now.');
  assert.equal(jobControlSucceeded('restart', 'version-conflict'), false);
});

test('the signal verbs word already-in-state and each refusal reason, never as a missing job', () => {
  assert.equal(jobControlMessage('signal', 'already-in-state'), 'The signal already holds this value.');
  assert.equal(jobControlMessage('clear-signal', 'already-in-state'), 'The job holds no signal by that name.');
  assert.equal(jobControlMessage('clear-signal', 'applied'), 'Signal cleared.');
  assert.match(jobControlMessage('clear-signal', 'rejected', 'job-not-finished'), /^Clear rejected: the job has not finished/);
  assert.match(jobControlMessage('signal', 'rejected', 'job-finished'), /has finished\. Clear the signal/);
  assert.match(jobControlMessage('signal', 'rejected', 'wait-expired'), /wait for it has expired/);
  assert.match(jobControlMessage('signal', 'rejected', 'value-differs'), /keeps its first/);
});

test('a rejected restart names every cause the restart statement has', () => {
  const message = jobControlMessage('restart', 'rejected');
  for (const cause of ['is executing', 'past its Strict deadline', 'firing is still outstanding', 'ancestor or descendant sits in its lane', 'schedule is full, orphaned or removed', 'definition is retired']) {
    assert.ok(message.includes(cause), cause);
  }
});

test('a rejected reschedule names the retired definition and the suspended namespace beside the status', () => {
  assert.match(jobControlMessage('reschedule', 'rejected'), /status does not allow it, its definition is retired, or its namespace is suspended/);
});

test('a rejected schedule pause names its end, a rejected trigger what holds the schedule', () => {
  assert.match(scheduleControlMessage('pause', 'rejected'), /time to pause until has already passed/);
  assert.match(scheduleControlMessage('trigger', 'rejected'), /namespace is suspended, the schedule is paused or at its capacity, or its job is not idle/);
});

test('schedule, outbox, and definition verbs word their own outcomes', () => {
  assert.equal(scheduleControlMessage('trigger', 'applied'), 'Schedule trigger applied.');
  // A pause or resume that changes nothing is not a missing schedule.
  assert.equal(scheduleControlMessage('pause', 'already-in-state'), 'The schedule is already paused until then.');
  assert.equal(scheduleControlMessage('resume', 'already-in-state'), 'The schedule is not paused.');
  assert.equal(scheduleControlMessage('pause', 'not-found'), 'Schedule not found.');
  assert.equal(scheduleControlMessage('remove', 'applied'), 'Schedule removed.');
  assert.equal(scheduleControlMessage('remove', 'rejected', 'declared in code'), 'Schedule remove rejected: declared in code');
  assert.match(scheduleControlMessage('remove', 'rejected'), /code-declared schedules cannot be removed/);
  assert.equal(scheduleControlMessage('pause', 'not-found'), 'Schedule not found.');
  assert.equal(outboxControlMessage('requeue', 'accepted'), 'Outbox requeue accepted; the next relay pass applies it.');
  assert.match(outboxControlMessage('discard', 'rejected'), /a pending discard command is already parked/);
  assert.equal(definitionControlMessage('retire', 'applied'), 'Definition retired.');
  assert.match(definitionControlMessage('overrides', 'version-conflict'), /^Definition override rejected/);
  assert.match(definitionControlMessage('retire', 'version-conflict'), /^Retire rejected/);
});
