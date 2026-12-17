// Run with Node's built-in test runner (see "npm test"). Asserts scheduleControlState matches the
// legacy ScheduleControls.svelte's `$: paused = status === 'paused'` behavior, plus trigger-now.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { scheduleControlState } from './scheduleControlState.ts';

test('active: pause and trigger offered, remove only for dynamic origin', () => {
  assert.deepEqual(scheduleControlState('active'), { paused: false, canPause: true, canTrigger: true, canRemove: false });
  assert.deepEqual(scheduleControlState('active', 'declared'), { paused: false, canPause: true, canTrigger: true, canRemove: false });
  assert.deepEqual(scheduleControlState('active', 'dynamic'), { paused: false, canPause: true, canTrigger: true, canRemove: true });
});

test('paused: resume in place of pause, and no trigger, which the server refuses until it resumes', () => {
  assert.deepEqual(scheduleControlState('paused', 'declared'), { paused: true, canPause: false, canTrigger: false, canRemove: false });
  assert.deepEqual(scheduleControlState('paused', 'dynamic'), { paused: true, canPause: false, canTrigger: false, canRemove: true });
});

test('orphaned: no pause and no trigger, which the server answers not-found', () => {
  assert.deepEqual(scheduleControlState('orphaned', 'declared'), { paused: false, canPause: false, canTrigger: false, canRemove: false });
});
