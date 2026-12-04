import { test } from 'node:test';
import assert from 'node:assert/strict';
import {
  deriveExecutions,
  executionGapSummary,
  executionPresentation,
  placeSteps,
  withRunningExecution
} from './executionsState.ts';
import type { EventItem, JobStepItem } from '../../api.ts';

let seq = 0;
function event(overrides: Partial<EventItem>): EventItem {
  seq += 1;
  return {
    eventId: String(seq),
    eventCode: 'job.execution-succeeded',
    createdAtUtc: '2026-08-09T10:00:0' + (seq % 10) + 'Z',
    jobNamespace: 'billing',
    entity: 'job',
    entityId: '7',
    subject: 'job_x',
    jobName: 'send-invoice',
    jobRef: 'job_x',
    lineageRootJobRef: null,
    tenantName: null,
    workerRef: null,
    executionNumber: 1,
    durationMs: null,
    message: null,
    actor: null,
    detailsText: null,
    ...overrides,
  };
}

test('a failed attempt derives its execution: finish, duration, worker, outcome, reason, and message', () => {
  const runs = deriveExecutions([
    event({
      eventCode: 'job.execution-failed',
      createdAtUtc: '2026-08-09T10:00:05.000Z',
      durationMs: 125,
      workerRef: 'wrk_7',
      message: 'boom',
      detailsText: '{"reason":"unhandled-exception","to":"ready"}',
    }),
  ]);
  assert.equal(runs.length, 1);
  const run = runs[0];
  assert.equal(run.outcome, 'failed');
  assert.equal(run.finishedAtUtc, '2026-08-09T10:00:05.000Z');
  assert.equal(run.durationMs, 125);
  assert.equal(run.workerRef, 'wrk_7');
  assert.equal(run.reason, 'unhandled-exception');
  assert.equal(run.message, 'boom');
});

test('the job\'s final failure is a failed execution with its reason', () => {
  const runs = deriveExecutions([
    event({ eventCode: 'job.failed', message: 'gave up', detailsText: '{"reason":"non-retryable-exception"}' }),
  ]);
  assert.equal(runs[0].outcome, 'failed');
  assert.equal(runs[0].reason, 'non-retryable-exception');
  assert.equal(runs[0].message, 'gave up');
});

test('an execution starts at its finish less its duration', () => {
  const runs = deriveExecutions([
    event({ eventCode: 'job.execution-succeeded', createdAtUtc: '2026-08-09T10:00:05.000Z', durationMs: 1250 }),
  ]);
  assert.equal(runs[0].outcome, 'succeeded');
  assert.equal(runs[0].startedAtUtc, '2026-08-09T10:00:03.750Z');
});

test('an orphan reclaim records no duration, so its start is unknown and its worker is the lease holder', () => {
  const runs = deriveExecutions([
    event({ eventCode: 'job.execution-orphaned', durationMs: null, workerRef: 'wrk_4', detailsText: '{"reason":"lease-expired","to":"ready"}' }),
  ]);
  assert.equal(runs[0].outcome, 'orphaned');
  assert.equal(runs[0].startedAtUtc, null);
  assert.equal(runs[0].workerRef, 'wrk_4');
  assert.equal(runs[0].reason, 'lease-expired');
});

test('a yielded attempt takes its outcome from the details', () => {
  const outcomes = ['rescheduled', 'suspended', 'paused', 'cancelled'].map(
    (outcome) => deriveExecutions([event({ eventCode: 'job.execution-yielded', detailsText: JSON.stringify({ outcome }) })])[0].outcome
  );
  assert.deepEqual(outcomes, ['rescheduled', 'suspended', 'paused', 'cancelled']);
});

test('an execution that slept reads Sleeping, and one that waits Waiting', () => {
  const runs = deriveExecutions([
    event({ executionNumber: 2, eventCode: 'job.execution-yielded', detailsText: '{"outcome":"slept"}' }),
    event({ executionNumber: 1, eventCode: 'job.execution-yielded', detailsText: '{"outcome":"suspended"}' }),
  ]);
  assert.deepEqual(runs.map((run) => executionPresentation(run.outcome).label), ['Sleeping', 'Waiting']);
});

test("a yielded attempt takes its sentence from the job's event written with it, not from a later one", () => {
  const at = '2026-08-09T10:00:00Z';
  const runs = deriveExecutions([
    event({ eventCode: 'job.execution-yielded', executionNumber: 3, createdAtUtc: at, detailsText: '{"outcome":"paused"}' }),
    event({ eventCode: 'job.paused', executionNumber: 3, createdAtUtc: at, message: 'awaiting manual review' }),
    event({ eventCode: 'job.resumed', executionNumber: 3, createdAtUtc: '2026-08-09T10:05:00Z' }),
    event({ eventCode: 'job.paused', executionNumber: 3, createdAtUtc: '2026-08-09T10:06:00Z', message: 'Paused by an operator' }),
    event({ eventCode: 'job.execution-yielded', executionNumber: 2, createdAtUtc: '2026-08-09T09:00:00Z', detailsText: '{"outcome":"slept"}' }),
    event({ eventCode: 'job.slept', executionNumber: 2, createdAtUtc: '2026-08-09T09:00:00Z', message: 'waiting' }),
    // A wait whose signal had already arrived: the job landed Ready and wrote no event of its own.
    event({ eventCode: 'job.execution-yielded', executionNumber: 1, createdAtUtc: '2026-08-09T08:00:00Z', detailsText: '{"outcome":"suspended"}' }),
  ]);
  assert.deepEqual(runs.map((run) => run.message), ['awaiting manual review', 'waiting', null]);
});

test('a yield whose outcome is missing, unrecognized, or unreadable maps to unknown', () => {
  for (const detailsText of [null, 'not json', '{"outcome":"mystery"}', '{"outcome":"executing"}', '{"outcome":7}']) {
    const runs = deriveExecutions([event({ eventCode: 'job.execution-yielded', detailsText })]);
    assert.equal(runs[0].outcome, 'unknown', String(detailsText));
  }
  assert.equal(executionPresentation('unknown').label, 'Unknown');
});

test('only closing events make rows: lifecycle events and an in-flight execution\'s note do not', () => {
  const runs = deriveExecutions([
    event({ eventCode: 'job.paused', executionNumber: null }),
    event({ eventCode: 'job.execution-failed', executionNumber: 2 }),
    event({ eventCode: 'job.note-recorded', executionNumber: 3 }),
  ]);
  assert.deepEqual(runs.map((run) => run.executionNumber), [2]);
});

test('of two closing events of an execution at one stamp, the higher event id wins', () => {
  const createdAtUtc = '2026-08-09T10:00:05.000Z';
  const runs = deriveExecutions([
    event({ eventId: '20', eventCode: 'job.execution-succeeded', executionNumber: 4, createdAtUtc }),
    event({ eventId: '9', eventCode: 'job.execution-orphaned', executionNumber: 4, createdAtUtc }),
    // As numbers the two ids past 2^53 are one value.
    event({ eventId: '9007199254740992', eventCode: 'job.execution-succeeded', executionNumber: 5, createdAtUtc }),
    event({ eventId: '9007199254740993', eventCode: 'job.execution-failed', executionNumber: 5, createdAtUtc }),
  ]);
  assert.deepEqual(runs.map((run) => [run.executionNumber, run.outcome]), [[5, 'failed'], [4, 'succeeded']]);
});

test('the later closing event of an execution wins by its time, whatever its id', () => {
  const runs = deriveExecutions([
    event({ eventId: '9', eventCode: 'job.execution-succeeded', executionNumber: 4, createdAtUtc: '2026-08-09T10:00:06.000Z' }),
    event({ eventId: '20', eventCode: 'job.execution-orphaned', executionNumber: 4, createdAtUtc: '2026-08-09T10:00:05.000Z' }),
  ]);
  assert.deepEqual(runs.map((run) => [run.executionNumber, run.outcome]), [[4, 'succeeded']]);
});

test('executions sort newest-first', () => {
  const runs = deriveExecutions([
    event({ executionNumber: 1 }),
    event({ executionNumber: 3 }),
    event({ executionNumber: 2 }),
  ]);
  assert.deepEqual(runs.map((run) => run.executionNumber), [3, 2, 1]);
});

test('the gap summary counts executions the events no longer show', () => {
  const runs = deriveExecutions([
    event({ executionNumber: 9, eventCode: 'job.execution-failed' }),
    event({ executionNumber: 10, eventCode: 'job.execution-succeeded' }),
  ]);
  assert.deepEqual(executionGapSummary(10, runs), { shown: 2, total: 10, missing: 8 });
  // Zero-events job: nothing derived, everything missing.
  assert.deepEqual(executionGapSummary(5, []), { shown: 0, total: 5, missing: 5 });
});

test('the gap total trusts the event feed when it runs ahead of the snapshot', () => {
  const runs = deriveExecutions([
    event({ executionNumber: 11, eventCode: 'job.execution-succeeded' }),
  ]);
  assert.deepEqual(executionGapSummary(10, runs), { shown: 1, total: 11, missing: 10 });
});

test('an executing job\'s attempt in flight is a running row from the job snapshot, with no start', () => {
  const finished = deriveExecutions([
    event({ executionNumber: 1, eventCode: 'job.execution-failed' }),
    event({ executionNumber: 2, eventCode: 'job.execution-failed' }),
  ]);
  const runs = withRunningExecution(finished, { status: 'executing', executionNumber: 3, leasedByWorkerRef: 'wrk_9' });
  assert.deepEqual(runs.map((run) => run.executionNumber), [3, 2, 1]);
  const running = runs[0];
  assert.equal(running.outcome, 'executing');
  assert.equal(running.workerRef, 'wrk_9');
  assert.equal(running.startedAtUtc, null);
  assert.equal(running.finishedAtUtc, null);
  assert.equal(running.durationMs, null);
  assert.equal(executionPresentation(running.outcome).label, 'Executing');
  assert.deepEqual(executionGapSummary(3, runs), { shown: 3, total: 3, missing: 0 });
});

test('a first attempt in flight is shown, not counted missing', () => {
  const runs = withRunningExecution([], { status: 'executing', executionNumber: 1, leasedByWorkerRef: 'wrk_9' });
  assert.deepEqual(runs.map((run) => run.outcome), ['executing']);
  assert.deepEqual(executionGapSummary(1, runs), { shown: 1, total: 1, missing: 0 });
});

test('the running attempt still counts earlier executions the events no longer show', () => {
  const runs = withRunningExecution([], { status: 'executing', executionNumber: 4, leasedByWorkerRef: 'wrk_9' });
  assert.deepEqual(executionGapSummary(4, runs), { shown: 1, total: 4, missing: 3 });
});

test('a closing event for the snapshot\'s attempt means the snapshot trails the feed: no running row', () => {
  const finished = deriveExecutions([event({ executionNumber: 2, eventCode: 'job.execution-succeeded' })]);
  const runs = withRunningExecution(finished, { status: 'executing', executionNumber: 2, leasedByWorkerRef: 'wrk_9' });
  assert.deepEqual(runs.map((run) => run.outcome), ['succeeded']);
});

test('a job that is not executing gets no running row', () => {
  const finished = deriveExecutions([event({ executionNumber: 1, eventCode: 'job.execution-failed' })]);
  const runs = withRunningExecution(finished, { status: 'ready', executionNumber: 1, leasedByWorkerRef: null });
  assert.equal(runs, finished);
});

let keySeq = 0;
function step(
  name: string,
  status: string,
  startedExecutionNumber: number,
  recordedExecutionNumber: number | null,
  createdAtUtc: string,
  modifiedAtUtc = createdAtUtc
): JobStepItem {
  keySeq += 1;
  const idempotencyKey = '0197a3c2-5b10-8e4f-9d21-' + String(keySeq).padStart(12, '0');
  return { name, status, failureMessage: null, createdAtUtc, modifiedAtUtc, startedExecutionNumber, recordedExecutionNumber, idempotencyKey };
}

// Each execution's line as the timeline reads it.
function lines(steps: JobStepItem[]): Record<number, string> {
  return Object.fromEntries(
    [...placeSteps(steps)].map(([number, line]) => [
      number,
      line.map((s) => s.name + (s.state === 'succeeded' ? ' ✓' : ' started') + (s.recordedIn != null ? ' · recorded in ' + s.recordedIn : '')).join('  ')
    ])
  );
}

test('a step begun and recorded in one execution sits under it, with no mark, and a reused one is not listed again', () => {
  // Execution 2 replayed book-shipment from its stored result and ran charge-card for the first time.
  assert.deepEqual(
    lines([
      step('charge-card', 'succeeded', 2, 2, '2026-08-09T08:05:00.010Z', '2026-08-09T08:05:00.020Z'),
      step('book-shipment', 'succeeded', 1, 1, '2026-08-09T08:00:00.010Z', '2026-08-09T08:00:00.020Z')
    ]),
    { 1: 'book-shipment ✓', 2: 'charge-card ✓' }
  );
});

test('a step begun in one execution and recorded in a later one sits under the first, which names the later one', () => {
  // Execution 1's worker was killed inside send-receipt; execution 2 ran it again and recorded its success.
  assert.deepEqual(
    lines([
      step('send-receipt', 'succeeded', 1, 2, '2026-08-09T08:00:00.030Z', '2026-08-09T08:05:00.040Z'),
      step('charge-card', 'succeeded', 1, 1, '2026-08-09T08:00:00.010Z', '2026-08-09T08:00:00.020Z')
    ]),
    { 1: 'charge-card ✓  send-receipt ✓ · recorded in 2' }
  );
});

test('a pending step reads started under the execution that began it, with no mark', () => {
  assert.deepEqual(
    lines([
      step('send-receipt', 'pending', 2, null, '2026-08-09T08:05:00.030Z'),
      step('charge-card', 'succeeded', 1, 1, '2026-08-09T08:00:00.010Z')
    ]),
    { 1: 'charge-card ✓', 2: 'send-receipt started' }
  );
});

test('an at-most-once step that did not succeed is started where it began, never failed, and names a later execution that recorded it', () => {
  // Execution 2 re-entered notify-carrier, which execution 1 began, and recorded it interrupted; post-ledger threw in 2.
  assert.deepEqual(
    lines([
      step('notify-carrier', 'interrupted', 1, 2, '2026-08-09T08:00:00.030Z', '2026-08-09T08:05:00.010Z'),
      step('post-ledger', 'failed', 2, 2, '2026-08-09T08:05:00.020Z')
    ]),
    { 1: 'notify-carrier started · recorded in 2', 2: 'post-ledger started' }
  );
});

test('steps are placed by their numbers when the workers\' clocks disagree', () => {
  // Execution 1's worker ran ten minutes ahead of execution 2's, so its start, and the step it began and execution 2
  // recorded, read later than everything execution 2 wrote.
  assert.deepEqual(
    lines([
      step('charge-card', 'succeeded', 1, 1, '2026-08-09T08:10:00.010Z'),
      step('send-receipt', 'succeeded', 1, 2, '2026-08-09T08:10:00.030Z', '2026-08-09T08:05:00.040Z'),
      step('archive-order', 'succeeded', 2, 2, '2026-08-09T08:05:00.050Z')
    ]),
    { 1: 'charge-card ✓  send-receipt ✓ · recorded in 2', 2: 'archive-order ✓' }
  );
});

test('a line runs by first start, then name, and each step keeps its idempotency key', () => {
  const steps = [
    step('b-step', 'succeeded', 1, 1, '2026-08-09T07:59:59.950Z', '2026-08-09T08:00:00.000Z'),
    step('a-step', 'succeeded', 1, 1, '2026-08-09T07:59:59.950Z'),
    step('first', 'succeeded', 1, 1, '2026-08-09T07:59:59.920Z')
  ];
  assert.deepEqual(lines(steps), { 1: 'first ✓  a-step ✓  b-step ✓' });
  assert.deepEqual(
    placeSteps(steps).get(1)?.map((s) => s.idempotencyKey),
    [steps[2], steps[1], steps[0]].map((s) => s.idempotencyKey)
  );
});
