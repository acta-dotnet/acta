import { test } from 'node:test';
import assert from 'node:assert/strict';
import { bareRef, compactRef, parseRef, sameRef } from './refs.ts';

const bare = 'job_0195c3e8a4f17d2e9b6a51c072c9e1a4';
const addressed = bare + '@eu';

test('a reference parses bare and addressed, each kind by its tag', () => {
  assert.deepEqual(parseRef(bare), { kind: 'job', hex: '0195c3e8a4f17d2e9b6a51c072c9e1a4', ledger: null });
  assert.deepEqual(parseRef(addressed), { kind: 'job', hex: '0195c3e8a4f17d2e9b6a51c072c9e1a4', ledger: 'eu' });
  assert.equal(parseRef('wrk_019f9b3508007e4dbfd13d9d20bc81f4@ledger01')?.kind, 'wrk');
  assert.equal(parseRef('alr_01a0083ad2c8768f88152ef8864d3a8c')?.kind, 'alr');
  // A ledger's name runs to 16 characters, with hyphens inside it.
  assert.equal(parseRef(bare + '@eu-west-1')?.ledger, 'eu-west-1');
  assert.equal(parseRef(bare + '@a234567890123456')?.ledger, 'a234567890123456');
  assert.equal(parseRef(bare + '@e')?.ledger, 'e');
  // An address may name its ledger by the ledger's reference, whose digits take any casing too.
  assert.equal(parseRef(bare + '@ldg_01a14f4d7b2a7c4f8e1d3b5a6c7e9f01')?.ledger, 'ldg_01a14f4d7b2a7c4f8e1d3b5a6c7e9f01');
  assert.equal(parseRef(bare + '@ldg_01A14F4D7B2A7C4F8E1D3B5A6C7E9F01')?.kind, 'job');
  // The digits take any casing, the tag and the ledger's name only lowercase.
  assert.equal(parseRef('job_0195C3E8A4F17D2E9B6A51C072C9E1A4@eu')?.hex, '0195C3E8A4F17D2E9B6A51C072C9E1A4');
});

test('anything else is no reference', () => {
  for (const value of [
    'JOB_0195c3e8a4f17d2e9b6a51c072c9e1a4',
    'ldg_0195c3e8a4f17d2e9b6a51c072c9e1a4',
    'job_0195c3e8a4f17d2e9b6a51c072c9e1a',
    bare + '@',
    bare + '@EU',
    bare + '@1eu',
    bare + '@-eu',
    bare + '@eu-',
    bare + '@a_b',
    bare + '@a2345678901234567',
    bare + '@ldg_01a14f4d7b2a7c4f8e1d3b5a6c7e9f0',
    bare + '@LDG_01a14f4d7b2a7c4f8e1d3b5a6c7e9f01',
    bare + '@ldg_01a14f4d7b2a7c4f8e1d3b5a6c7e9f01@eu',
    bare + '@eu@us',
    'billing/send-invoice'
  ]) {
    assert.equal(parseRef(value), null, value);
  }
});

test('the bare reference drops the ledger name, and leaves any other value as it is', () => {
  assert.equal(bareRef(addressed), bare);
  assert.equal(bareRef(bare), bare);
  assert.equal(bareRef(bare + '@ldg_01a14f4d7b2a7c4f8e1d3b5a6c7e9f01'), bare);
  assert.equal(bareRef('marko@corp'), 'marko@corp');
});

test('an address and its bare reference name one thing', () => {
  assert.equal(sameRef(addressed, bare), true);
  assert.equal(sameRef(bare, addressed), true);
  assert.equal(sameRef(addressed, addressed), true);
  assert.equal(sameRef(addressed, 'job_0195c3e8a4f17d2e9b6a51c072c9e1a5'), false);
  assert.equal(sameRef(addressed, null), false);
  assert.equal(sameRef(undefined, undefined), false);
});

test('a reference names one thing in any casing of its digits, as the server reads it', () => {
  assert.equal(bareRef('job_0195C3E8A4F17D2E9B6A51C072C9E1A4@eu'), bare);
  assert.equal(sameRef('job_0195C3E8A4F17D2E9B6A51C072C9E1A4', addressed), true);
  assert.equal(sameRef('Marko', 'marko'), false);
});

test('the compact label is the same for a bare and an addressed reference', () => {
  assert.equal(compactRef(bare), 'job…72c9e1a4');
  assert.equal(compactRef(addressed), 'job…72c9e1a4');
  assert.equal(compactRef('wrk_019f9b3508007e4dbfd13d9d20bc81f4@eu'), 'wrk…20bc81f4');
  assert.equal(compactRef('not-a-ref'), 'not-a-ref');
});
