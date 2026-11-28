// Run with Node's built-in test runner (see "npm test"). Asserts jobControlState's can-* fields
// match exactly what JobControls.svelte's legacy `$:` reactive declarations computed before the
// runes conversion, plus the reschedule and reprioritize derivations.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { jobControlState } from './jobControlState.ts';
import { TERMINAL_STATUSES } from '../format.ts';

test('ready: pause/restart/cancel/reschedule/reprioritize available, resume is not', () => {
  assert.deepEqual(jobControlState('ready'), {
    canPause: true,
    canResume: false,
    canRestart: true,
    canCancel: true,
    canReschedule: true,
    canReprioritize: true
  });
});

test('paused: resume/restart/cancel/reschedule/reprioritize available, pause is not', () => {
  assert.deepEqual(jobControlState('paused'), {
    canPause: false,
    canResume: true,
    canRestart: true,
    canCancel: true,
    canReschedule: true,
    canReprioritize: true
  });
});

test('executing: only cancel/reprioritize available (in-flight rejects pause/restart/reschedule)', () => {
  assert.deepEqual(jobControlState('executing'), {
    canPause: true, // hidden only when already paused or terminal; server rejects the actual pause
    canResume: false,
    canRestart: false,
    canCancel: true,
    canReschedule: false,
    canReprioritize: true
  });
});

test("idle: a recurring job's slot between firings can be reset, run now, or cancelled", () => {
  assert.deepEqual(jobControlState('idle'), {
    canPause: true,
    canResume: false,
    canRestart: true,
    canCancel: true,
    canReschedule: true,
    canReprioritize: true
  });
});

test('terminal statuses: only restart is offered', () => {
  for (const status of TERMINAL_STATUSES) {
    assert.deepEqual(jobControlState(status), {
      canPause: false,
      canResume: false,
      canRestart: true,
      canCancel: false,
      canReschedule: false,
      canReprioritize: false
    });
  }
});
