import assert from 'node:assert/strict';
import test from 'node:test';
import { ApiError } from '../api.ts';
import { ledgerFault } from './ledgerFault.ts';

test("a ledger's fault is told by the reason the host gave, then by the status", () => {
  const kind = (error: unknown) => ledgerFault(error)?.kind ?? null;

  assert.equal(kind(null), null);
  assert.equal(kind(new ApiError(502, 'Ledger unreachable.', "Ledger 'us' did not answer.", null, 'ledger-unreachable')), 'unreachable');
  assert.equal(kind(new ApiError(400, 'Invalid request.', 'Another ledger answered.', null, 'ledger-mismatch')), 'mismatch');
  assert.equal(kind(new ApiError(401, 'Sign-in refused.', null, null)), 'unauthorized');
  assert.equal(kind(new ApiError(403, 'Permission denied.', null, null)), 'unauthorized');
  assert.equal(kind(new ApiError(503, 'Backend unavailable.', null, null)), 'error');
  assert.equal(ledgerFault(new Error('The list did not end.'))?.reason, 'The list did not end.');
});
