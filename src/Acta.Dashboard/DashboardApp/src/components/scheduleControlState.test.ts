// Run with Node's built-in test runner (see "npm test"). Asserts scheduleControlState matches the
// legacy ScheduleControls.svelte's `$: paused = status === 'paused'` behavior, plus trigger-now.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { scheduleControlState } from './scheduleControlState.ts';

test('active: not paused, trigger available, remove only for dynamic origin', () => {
  assert.deepEqual(scheduleControlState('active'), { paused: false, canTrigger: true, canRemove: false });
  assert.deepEqual(scheduleControlState('active', 'declared'), { paused: false, canTrigger: true, canRemove: false });
  assert.deepEqual(scheduleControlState('active', 'dynamic'), { paused: false, canTrigger: true, canRemove: true });
});

test('paused: paused true, trigger still available (an operator override)', () => {
  assert.deepEqual(scheduleControlState('paused', 'declared'), { paused: true, canTrigger: true, canRemove: false });
  assert.deepEqual(scheduleControlState('paused', 'dynamic'), { paused: true, canTrigger: true, canRemove: true });
});

test('orphaned: not paused, trigger hidden (no declaration to fire)', () => {
  assert.deepEqual(scheduleControlState('orphaned', 'declared'), { paused: false, canTrigger: false, canRemove: false });
});
