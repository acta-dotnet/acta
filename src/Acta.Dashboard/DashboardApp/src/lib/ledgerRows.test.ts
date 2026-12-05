import assert from 'node:assert/strict';
import test from 'node:test';
import { ApiError, type Capabilities } from '../api.ts';
import { bounded, ledgerRow, troubleFirst } from './ledgerRows.ts';

const capabilities = (displayName: string | null, provider: string): Capabilities => ({
  controlsEnabled: false,
  provider,
  schema: 'acta',
  confirmationHeader: 'X-Acta-Confirm',
  permissions: ['acta.read'],
  ledger: { ledgerName: 'eu', displayName, description: null }
});
const unreachable = new ApiError(502, 'Ledger unreachable.', "Ledger 'us' did not answer.", null, 'ledger-unreachable');
const refused = new ApiError(403, 'Permission denied.', null, null);

test('a row reads its name from the list and the rest from what the ledger answered', () => {
  const eu = { ledgerName: 'eu', isHome: true };

  assert.deepEqual(ledgerRow(eu, undefined), { name: 'eu', isHome: true, displayName: null, provider: null, fault: null, state: 'unknown' });
  const answered = ledgerRow(eu, { capabilities: capabilities('EU · Frankfurt', 'pg') });
  assert.deepEqual([answered.displayName, answered.provider, answered.state], ['EU · Frankfurt', 'pg', 'ok']);
  // An error speaks for the ledger now, whatever it answered before.
  const down = ledgerRow(eu, { capabilities: capabilities('EU · Frankfurt', 'pg'), error: unreachable });
  assert.deepEqual([down.displayName, down.provider, down.state, down.fault?.word], [null, null, 'unreachable', 'Unreachable']);
});

test('the ledgers that need attention come first, and a refused sign-in is not one of them', () => {
  const rows = [
    ledgerRow({ ledgerName: 'eu', isHome: true }, { capabilities: capabilities(null, 'pg') }),
    ledgerRow({ ledgerName: 'sa', isHome: false }, { error: refused }),
    ledgerRow({ ledgerName: 'us', isHome: false }, { error: unreachable }),
    ledgerRow({ ledgerName: 'apac', isHome: false }, undefined)
  ];

  assert.deepEqual(troubleFirst(rows).map((row) => row.name), ['us', 'eu', 'sa', 'apac']);
});

test('a gate runs what it is handed in order, never more than its limit at once, across every caller', async () => {
  let running = 0;
  let most = 0;
  const started: number[] = [];
  const gate = bounded(3);
  const run = (item: number) => async () => {
    started.push(item);
    most = Math.max(most, ++running);
    await new Promise((resolve) => setTimeout(resolve, 1));
    running--;
  };

  // Two callers at once, as a list closed and opened again while its first asks are still out.
  await Promise.all([...[1, 2, 3, 4].map((item) => gate(run(item))), ...[5, 6, 7].map((item) => gate(run(item)))]);
  assert.deepEqual(started, [1, 2, 3, 4, 5, 6, 7]);
  assert.equal(most, 3);

  // A run that throws gives its place to the next one.
  await assert.rejects(gate(() => Promise.reject(new Error('down'))));
  await gate(run(8));
  assert.deepEqual(started.at(-1), 8);
});
