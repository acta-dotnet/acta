import { test } from 'node:test';
import assert from 'node:assert/strict';
import { ApiError } from '../api.ts';
import { ledgerMismatch } from './ledgerMismatch.ts';

const sentence = "job_0195c3e8a4f17d2e9b6a51c072c9e1a4 is addressed to ledger 'zz', and this database is ledger 'eu'.";

test('a refusal of a ref addressed to another ledger is known by its reasonCode, and reads its sentence', () => {
  assert.equal(ledgerMismatch(new ApiError(400, 'Invalid request.', sentence, null, 'ledger-mismatch')), sentence);
});

test('any other error is no ledger mismatch', () => {
  for (const error of [
    new ApiError(400, 'Invalid request.', 'jobRef is not a valid job ref.', null),
    new ApiError(404, 'Job not found.', null, null),
    new ApiError(409, 'Enqueue rejected.', 'The namespace is suspended.', null, 'namespace-suspended'),
    new Error(sentence),
    null
  ]) {
    assert.equal(ledgerMismatch(error), null, String(error));
  }
});
