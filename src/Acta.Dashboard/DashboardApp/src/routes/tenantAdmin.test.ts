// Run with Node's built-in test runner (see "npm test").
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { buildTenantDetailsPayload, tenantAdminNeedsReload, versionAfterStatus } from './tenantAdmin.ts';

test('buildTenantDetailsPayload trims input and keeps a real value', () => {
  assert.deepEqual(buildTenantDetailsPayload({ displayName: '  Acme Corp  ', description: ' primary tenant ' }), {
    displayName: 'Acme Corp',
    description: 'primary tenant'
  });
});

test('buildTenantDetailsPayload sends null for a blank field, clearing that column', () => {
  assert.deepEqual(buildTenantDetailsPayload({ displayName: '', description: '   ' }), { displayName: null, description: null });
});

test('tenantAdminNeedsReload is false for applied and already-in-state - both are successes', () => {
  assert.equal(tenantAdminNeedsReload('applied'), false);
  assert.equal(tenantAdminNeedsReload('already-in-state'), false);
});

test('tenantAdminNeedsReload is true for not-found and version-conflict - never silently resend', () => {
  assert.equal(tenantAdminNeedsReload('not-found'), true);
  assert.equal(tenantAdminNeedsReload('version-conflict'), true);
});

test("versionAfterStatus takes the answered version when it can only be the operator's own write", () => {
  assert.equal(versionAfterStatus(4, { action: 'applied', version: 5 }), 5);
});

test('versionAfterStatus keeps the snapshot version otherwise, as when another write came between', () => {
  assert.equal(versionAfterStatus(4, { action: 'applied', version: 6 }), 4);
  assert.equal(versionAfterStatus(4, { action: 'already-in-state', version: 5 }), 4);
  assert.equal(versionAfterStatus(4, { action: 'not-found', version: null }), 4);
  assert.equal(versionAfterStatus(4, { action: 'version-conflict', version: null }), 4);
});
