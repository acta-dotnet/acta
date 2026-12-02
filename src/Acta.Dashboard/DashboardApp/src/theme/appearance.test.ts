import { afterEach, test } from 'node:test';
import assert from 'node:assert/strict';
import { get } from 'svelte/store';
import {
  DEFAULT_APPEARANCE,
  appearance,
  loadAppearance,
  resetAppearance,
  textSizeRowHeight,
} from './appearance.ts';

const records = new Map<string, string>();

function installStorage(): void {
  records.clear();
  Object.defineProperty(globalThis, 'localStorage', {
    configurable: true,
    value: {
      getItem: (key: string) => records.get(key) ?? null,
      setItem: (key: string, value: string) => records.set(key, value),
    },
  });
}

afterEach(() => {
  Reflect.deleteProperty(globalThis, 'localStorage');
  resetAppearance();
});

test('default settings', () => {
  installStorage();
  assert.deepEqual(loadAppearance(), DEFAULT_APPEARANCE);
});

test('valid persisted settings', () => {
  installStorage();
  records.set('acta-appearance-v2', JSON.stringify({
    version: 2,
    theme: 'paper',
    accent: 'violet',
    textSize: 'large',
  }));
  assert.deepEqual(loadAppearance(), {
    version: 2,
    theme: 'paper',
    accent: 'violet',
    textSize: 'large',
  });
});

test('a field that is unknown or missing takes its default, and the others are kept', () => {
  installStorage();
  for (const [stored, expected] of [
    [{ theme: 'dark', accent: 'cobalt', textSize: 'large' }, { theme: 'system', accent: 'cobalt', textSize: 'large' }],
    [{ theme: 'midnight', accent: 'orange', textSize: 'small' }, { theme: 'midnight', accent: 'emerald', textSize: 'small' }],
    [{ theme: 'paper', accent: 'amber', textSize: 'compact' }, { theme: 'paper', accent: 'amber', textSize: 'default' }],
    [{ theme: 'light' }, { theme: 'light', accent: 'emerald', textSize: 'default' }],
  ] as const) {
    records.set('acta-appearance-v2', JSON.stringify(stored));
    assert.deepEqual(loadAppearance(), { version: 2, ...expected });
  }
});

for (const [name, value] of [
  ['invalid JSON', '{'],
  ['not an object', '"paper"'],
] as const) {
  test(name, () => {
    installStorage();
    records.set('acta-appearance-v2', value);
    assert.deepEqual(loadAppearance(), DEFAULT_APPEARANCE);
  });
}

test('a setting stored before the four themes is ignored', () => {
  installStorage();
  records.set('acta-appearance-v1', JSON.stringify({ version: 1, theme: 'paper', accent: 'violet', textSize: 'large' }));
  assert.deepEqual(loadAppearance(), DEFAULT_APPEARANCE);
});

test('storage unavailable', () => {
  Object.defineProperty(globalThis, 'localStorage', {
    configurable: true,
    value: {
      getItem: () => { throw new Error('unavailable'); },
      setItem: () => { throw new Error('unavailable'); },
    },
  });
  assert.deepEqual(loadAppearance(), DEFAULT_APPEARANCE);
  assert.doesNotThrow(() => resetAppearance());
});

test('persisted system theme is honored', () => {
  installStorage();
  records.set('acta-appearance-v2', JSON.stringify({ version: 2, theme: 'system', accent: 'emerald', textSize: 'default' }));
  assert.equal(loadAppearance().theme, 'system');
});

test('reset restores System, Emerald, and Default atomically', () => {
  installStorage();
  appearance.set({ version: 2, theme: 'paper', accent: 'violet', textSize: 'large' });
  resetAppearance();
  assert.deepEqual(get(appearance), DEFAULT_APPEARANCE);
});

test('text-size row heights match the CSS contract', () => {
  assert.equal(textSizeRowHeight('small'), 38);
  assert.equal(textSizeRowHeight('default'), 44);
  assert.equal(textSizeRowHeight('large'), 50);
});
