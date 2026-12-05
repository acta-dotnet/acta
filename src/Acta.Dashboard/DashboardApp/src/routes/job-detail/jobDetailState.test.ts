import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import {
  activeWaitLabel,
  buildIncidentSummary,
  childRollup,
  claimingWorkerCount,
  executionLabel,
  mergeJobEvents,
  payloadFormatLabel
} from './jobDetailState.ts';
import type { EventItem } from '../../api.ts';
import type { JobDetail } from './types.ts';

const event = (eventId: string, createdAtUtc: string, message: string | null = null, detailsText: string | null = null): EventItem => ({
  eventId,
  createdAtUtc,
  message,
  actor: null,
  detailsText,
  eventCode: `event-${eventId}`,
  jobNamespace: 'billing',
  entity: 'job',
  entityId: '1',
  subject: 'job_1',
  jobName: 'invoice',
  jobRef: 'job_1',
  lineageRootJobRef: null,
  tenantName: null,
  workerRef: null,
  executionNumber: 1,
  durationMs: null
});

test('event head replaces overlapping history without duplicating immutable pages', () => {
  const merged = mergeJobEvents(
    [event('4', '2026-01-04T00:00:00Z'), event('3', '2026-01-03T00:00:00Z')],
    [
      [event('3', '2026-01-03T00:00:00Z'), event('2', '2026-01-02T00:00:00Z')],
      [event('1', '2026-01-01T00:00:00Z')]
    ]
  );

  assert.deepEqual(merged.map((item) => item.eventId), ['4', '3', '2', '1']);
});

test('child rollup is deterministic by count then status', () => {
  const child = (status: string) => ({ jobRef: status, jobName: status, status, createdAtUtc: '', modifiedAtUtc: '' });
  assert.deepEqual(childRollup([child('ready'), child('failed'), child('ready'), child('cancelled')]), [
    ['ready', 2],
    ['cancelled', 1],
    ['failed', 1]
  ]);
});

test('a child wait reads as a child job, not as a timer', () => {
  // The wire value is the kebab code the CheckpointKindCode converter writes, and the checkpoint name is
  // the framework key the parent's latch is stored under.
  assert.deepEqual(activeWaitLabel('child', 'sys.child.0193a4f2c7e87b10a2b4c6d8e0f13579'), {
    kind: 'child',
    name: 'job_0193a4f2c7e87b10a2b4c6d8e0f13579'
  });
  assert.deepEqual(activeWaitLabel('child', 'echo'), { kind: 'child', name: 'echo' });
  assert.deepEqual(activeWaitLabel('signal', 'approval'), { kind: 'signal', name: 'approval' });
  assert.deepEqual(activeWaitLabel('timer', 'nightly'), { kind: 'timer', name: 'nightly' });
});

test("a child wait names the child by the ref the wait gives, an address on a named ledger, over the key's bare ref", () => {
  const address = 'job_0193a4f2c7e87b10a2b4c6d8e0f13579@eu';
  assert.deepEqual(activeWaitLabel('child', 'sys.child.0193a4f2c7e87b10a2b4c6d8e0f13579', address), { kind: 'child', name: address });
  // A child the parent named keeps its name; the ref stands beside it where the page shows one.
  assert.deepEqual(activeWaitLabel('child', 'echo', address), { kind: 'child', name: 'echo' });
});

test('a permanent job counts its executions across firings; any other job names its execution', () => {
  assert.equal(executionLabel({ kind: 'permanent', executionNumber: 28 }), '28 executions');
  assert.equal(executionLabel({ kind: 'permanent', executionNumber: 1 }), '1 execution');
  assert.equal(executionLabel({ kind: 'ordinary', executionNumber: 28 }), 'execution 28');
});

test('an unfamiliar wait kind names itself instead of borrowing another kind name', () => {
  // A child latch used to land here and be announced as a timer, because the panels asked only
  // whether the kind was a signal.
  assert.deepEqual(activeWaitLabel('Progress', 'sys.progress'), { kind: 'progress', name: 'sys.progress' });
  // A child latch whose name is not the framework key keeps the name verbatim, as the explainer does.
  assert.deepEqual(activeWaitLabel('child', 'legacy-latch'), { kind: 'child', name: 'legacy-latch' });
});

// The names are the server's own: each is read from JobPayloadFormat.cs, so a rename there fails here.
test("payload format names match the server's JobPayloadFormat", () => {
  const source = readFileSync(new URL('../../../../../Acta/Payloads/JobPayloadFormat.cs', import.meta.url), 'utf8');
  const builtIn = (id: number) => source.match(new RegExp(`BuiltIn\\(${id}, "([a-z-]+)"\\)`))?.[1];
  assert.equal(payloadFormatLabel(0), source.match(/NoneName = "([a-z-]+)"/)?.[1]);
  assert.equal(payloadFormatLabel(1), builtIn(1));
  assert.equal(payloadFormatLabel(2), builtIn(2));
  assert.match(source, /_ => Custom\(id, \$"custom-\{id\}"\)/);
  assert.equal(payloadFormatLabel(200), 'custom-200');
});

test('incident summary includes current evidence in newest-first order', () => {
  const snapshot = {
    jobRef: 'job_1',
    jobNamespace: 'billing',
    jobName: 'invoice',
    status: 'failed',
    createdAtUtc: '2026-01-01T00:00:00Z',
    modifiedAtUtc: '2026-01-02T00:00:00Z'
  } as JobDetail;
  const summary = buildIncidentSummary(
    snapshot,
    null,
    [event('1', '2026-01-01T00:00:00Z', null, '{"reason":"wait-timed-out"}'), event('2', '2026-01-02T00:00:00Z', 'timeout')],
    'http://localhost/#/jobs/job_1'
  );

  assert.match(summary, /Acta incident: job_1/);
  assert.ok(summary.indexOf('event-2') < summary.indexOf('event-1'));
  assert.match(summary, /event-2: timeout/);
  assert.match(summary, /event-1: wait-timed-out/);
  assert.match(summary, /Dashboard: http:\/\/localhost\/#\/jobs\/job_1/);
});

test('incident summary names the lease holder by its ref, with its deployment version beside it', () => {
  const snapshot = { jobRef: 'job_1', jobNamespace: 'billing', jobName: 'invoice', status: 'executing' } as JobDetail;
  const lease = {
    workerRef: 'wrk_9',
    workerVersion: '1.0.0',
    expiresAtUtc: '2026-01-02T00:00:00Z',
    expired: false,
    workerLastSeenAtUtc: null,
    workerDead: false,
    recoveryExpectation: ''
  };
  const explanation = {
    headline: 'Executing.',
    activeWait: null,
    lease,
    lastExecutedBy: null,
    steps: [],
    stepsHasMore: false,
    reason: null,
    nextActions: []
  };

  const summary = buildIncidentSummary(snapshot, explanation, [], 'http://localhost/#/jobs/job_1');

  assert.match(summary, /Lease: worker wrk_9 \(version 1\.0\.0\), expires 2026-01-02T00:00:00Z/);
});

test('incident summary names a waited-on child once, by the address the wait gives, and a named one beside its name', () => {
  const snapshot = { jobRef: 'job_1', jobNamespace: 'billing', jobName: 'invoice', status: 'suspended' } as JobDetail;
  const address = 'job_0193a4f2c7e87b10a2b4c6d8e0f13579@eu';
  const waitingOn = (name: string) => ({
    headline: 'Waiting.',
    activeWait: { kind: 'child', name, dueAtUtc: null, childJobRef: address },
    lease: null,
    lastExecutedBy: null,
    steps: [],
    stepsHasMore: false,
    reason: null,
    nextActions: []
  });

  const unnamed = buildIncidentSummary(snapshot, waitingOn('sys.child.0193a4f2c7e87b10a2b4c6d8e0f13579'), [], '');
  assert.match(unnamed, new RegExp(`^Active wait: child ${address}$`, 'm'));
  const named = buildIncidentSummary(snapshot, waitingOn('echo'), [], '');
  assert.match(named, new RegExp(`^Active wait: child echo \\(${address}\\)$`, 'm'));
});

test('only an active worker with a current heartbeat counts as able to claim a ready job', () => {
  const workers = [
    { status: 'active', stale: false },
    { status: 'active', stale: true },
    { status: 'draining', stale: false },
    { status: 'dead', stale: false }
  ];
  assert.equal(claimingWorkerCount(workers), 1);
  assert.equal(claimingWorkerCount(workers.slice(1)), 0);
});
