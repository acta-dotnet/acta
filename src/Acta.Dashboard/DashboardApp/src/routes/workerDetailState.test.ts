import assert from 'node:assert/strict';
import test from 'node:test';
import { workerStatusInterpretation, workerSupportSummary, workerVerdict, type WorkerDetailShape } from './workerDetailState.ts';

test('worker status interpretations distinguish lifecycle states', () => {
  assert.match(workerStatusInterpretation('active'), /eligible to claim/);
  assert.match(workerStatusInterpretation('draining'), /without claiming new/);
  assert.match(workerStatusInterpretation('stopped'), /Stopped cleanly/);
  assert.match(workerStatusInterpretation('dead'), /expired unexpectedly/);
});

test('a live worker the server judges stale reads as stale in the warning tone, never as healthy', () => {
  assert.deepEqual(workerVerdict({ status: 'active', stale: false }), {
    tone: 'ok',
    heading: 'Active and healthy',
    sentence: 'Live and eligible to claim jobs in its namespace.'
  });
  const reclaimable = 'No heartbeat within the lease window, so its jobs can be reclaimed.';
  assert.deepEqual(workerVerdict({ status: 'active', stale: true }), { tone: 'warn', heading: 'Active but stale', sentence: reclaimable });
  assert.deepEqual(workerVerdict({ status: 'draining', stale: true }), { tone: 'warn', heading: 'Draining but stale', sentence: reclaimable });
  assert.equal(workerVerdict({ status: 'dead', stale: false }).heading, 'Dead: the worker is offline');
});

test('worker support summary carries durable identity and version evidence', () => {
  const worker: WorkerDetailShape = {
    workerRef: 'wrk_019f9b3508007e4dbfd13d9d20bc81f4',
    jobNamespace: 'billing',
    status: 'active',
    hostName: 'host-a',
    deploymentVersion: 'deploy-1',
    engineVersion: 'engine-1',
    dotnetVersion: '.NET 10',
    processId: 4242,
    maxConcurrentExecutors: 8,
    lastSeenAtUtc: '2026-07-14T08:00:00Z',
    stale: false,
    startedAtUtc: '2026-07-14T07:00:00Z',
    modifiedAtUtc: '2026-07-14T08:00:00Z'
  };

  const summary = workerSupportSummary(worker);
  assert.match(summary, /Acta worker wrk_019f9b3508007e4dbfd13d9d20bc81f4/);
  assert.match(summary, /host-a\/4242/);
  assert.match(summary, /deploy-1/);
  assert.match(summary, /Last heartbeat: 2026-07-14/);
  assert.match(summary, /^Status: active$/m);
  assert.match(workerSupportSummary({ ...worker, stale: true }), /^Status: active \(stale: /m);
});
