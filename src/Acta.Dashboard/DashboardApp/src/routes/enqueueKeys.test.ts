// Run with Node's built-in test runner (see "npm test").
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { checkKey, keyHint, KEY_LIMITS } from './enqueueKeys.ts';

test('an empty field is omitted and a whitespace-only one is an error, not a silent omission', () => {
  assert.deepEqual(checkKey('', 'idempotency'), { value: null, error: null });
  assert.equal(checkKey('   ', 'idempotency').value, null);
  assert.match(checkKey('   ', 'idempotency').error ?? '', /at least one character/);
});

test('outer whitespace is trimmed and case is kept', () => {
  assert.deepEqual(checkKey('  ORDER#42 ', 'correlation'), { value: 'ORDER#42', error: null });
  assert.deepEqual(checkKey('auth0|Abc', 'idempotency'), { value: 'auth0|Abc', error: null });
});

test('the normalized length boundary is 128 for an idempotency key and 64 for a correlation key', () => {
  const idempotency = 'k'.repeat(KEY_LIMITS.idempotency);
  const correlation = 'c'.repeat(KEY_LIMITS.correlation);
  assert.equal(checkKey(` ${idempotency} `, 'idempotency').value, idempotency);
  assert.equal(checkKey(`${correlation}`, 'correlation').value, correlation);
  assert.equal(checkKey(idempotency + 'x', 'idempotency').error, 'Key length 129 exceeds the 128-char limit.');
  assert.equal(checkKey(correlation + 'x', 'correlation').error, 'Key length 65 exceeds the 64-char limit.');
});

test('a key is any text: inner spaces and any script are kept as typed', () => {
  assert.deepEqual(checkKey(' order 42 ', 'correlation'), { value: 'order 42', error: null });
  assert.deepEqual(checkKey('naročilo-42', 'idempotency'), { value: 'naročilo-42', error: null });
  assert.deepEqual(checkKey('注文 😀', 'concurrency'), { value: '注文 😀', error: null });
});

test('a control character and half of a surrogate pair are refused with the reason', () => {
  for (const key of ['nul\0inside', 'tab\tinside', 'line\nbreak', 'escape\x1binside', 'delete\x7finside', 'next\x85line']) {
    assert.match(checkKey(key, 'idempotency').error ?? '', /no control character/);
  }
  assert.match(checkKey('half-\ud83d', 'idempotency').error ?? '', /surrogate pair/);
  assert.match(checkKey('\ude00-half', 'correlation').error ?? '', /surrogate pair/);
});

test('the length is counted as the server counts it, in UTF-16 code units', () => {
  assert.equal(checkKey('😀'.repeat(64), 'idempotency').value, '😀'.repeat(64));
  assert.equal(checkKey('😀'.repeat(64) + 'x', 'idempotency').error, 'Key length 129 exceeds the 128-char limit.');
});

test('the sys. prefix is reserved for idempotency keys only, in any case', () => {
  assert.match(checkKey('SYS.retention', 'idempotency').error ?? '', /reserved/);
  assert.match(checkKey('sys.x', 'idempotency').error ?? '', /reserved/);
  assert.deepEqual(checkKey('sys.trace-1', 'correlation'), { value: 'sys.trace-1', error: null });
  assert.deepEqual(checkKey('system-42', 'idempotency'), { value: 'system-42', error: null });
});

test('a concurrency key keeps its case, may start with sys., and is at most 128 characters', () => {
  assert.deepEqual(checkKey(' Customer:42 ', 'concurrency'), { value: 'Customer:42', error: null });
  assert.deepEqual(checkKey('sys.lock', 'concurrency'), { value: 'sys.lock', error: null });
  assert.equal(checkKey('k'.repeat(129), 'concurrency').error, 'Key length 129 exceeds the 128-char limit.');
});

test('the hint names the limit of each kind', () => {
  assert.match(keyHint('idempotency'), /128/);
  assert.match(keyHint('correlation'), /64/);
});
