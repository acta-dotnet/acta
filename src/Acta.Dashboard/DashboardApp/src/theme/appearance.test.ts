import { readFileSync } from 'node:fs';
import { afterEach, test } from 'node:test';
import assert from 'node:assert/strict';
import { get } from 'svelte/store';
import {
  DEFAULT_APPEARANCE,
  appearance,
  gridRowHeight,
  loadAppearance,
  resetAppearance,
  setMatchOs,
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
    tableDensity: 'compact',
    timestamps: 'utc',
  }));
  assert.deepEqual(loadAppearance(), {
    version: 2,
    theme: 'paper',
    accent: 'violet',
    textSize: 'large',
    tableDensity: 'compact',
    timestamps: 'utc',
  });
});

test('a setting stored before table density and timestamps existed loads with comfortable tables and relative times', () => {
  installStorage();
  records.set('acta-appearance-v2', JSON.stringify({ version: 2, theme: 'paper', accent: 'violet', textSize: 'large' }));
  assert.deepEqual(loadAppearance(), {
    version: 2,
    theme: 'paper',
    accent: 'violet',
    textSize: 'large',
    tableDensity: 'comfortable',
    timestamps: 'relative',
  });
});

test('a field that is unknown or missing takes its default, and the others are kept', () => {
  installStorage();
  for (const [stored, expected] of [
    [{ theme: 'dark', accent: 'cobalt', textSize: 'large' }, { theme: 'system', accent: 'cobalt', textSize: 'large' }],
    [{ theme: 'midnight', accent: 'orange', textSize: 'small' }, { theme: 'midnight', accent: 'emerald', textSize: 'small' }],
    [{ theme: 'paper', accent: 'amber', textSize: 'compact' }, { theme: 'paper', accent: 'amber', textSize: 'default' }],
    [{ theme: 'light' }, { theme: 'light', accent: 'emerald', textSize: 'default' }],
    [{ theme: 'light', tableDensity: 'dense' }, { theme: 'light', accent: 'emerald', textSize: 'default' }],
    [{ tableDensity: 'compact' }, { theme: 'system', accent: 'emerald', textSize: 'default', tableDensity: 'compact' }],
    [{ timestamps: 'zulu' }, { theme: 'system', accent: 'emerald', textSize: 'default' }],
    [{ timestamps: 'local' }, { theme: 'system', accent: 'emerald', textSize: 'default', timestamps: 'local' }],
  ] as const) {
    records.set('acta-appearance-v2', JSON.stringify(stored));
    assert.deepEqual(loadAppearance(), { version: 2, tableDensity: 'comfortable', timestamps: 'relative', ...expected });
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
  appearance.set({ version: 2, theme: 'paper', accent: 'violet', textSize: 'large', tableDensity: 'compact', timestamps: 'utc' });
  resetAppearance();
  assert.deepEqual(get(appearance), DEFAULT_APPEARANCE);
});

test('Match OS turned off keeps the theme on screen as the stored choice', () => {
  installStorage();
  appearance.set({ ...DEFAULT_APPEARANCE, theme: 'system' });
  setMatchOs(false);
  // Nothing here states an OS preference, which reads as dark.
  assert.equal(get(appearance).theme, 'graphite');
  setMatchOs(true);
  assert.equal(get(appearance).theme, 'system');
});

test('the grid is told the row height the stylesheet sets, for every text size and density', () => {
  const tokens = readFileSync(new URL('../design/tokens.css', import.meta.url), 'utf8').replace(/\/\*[\s\S]*?\*\//g, '');
  const declared = (selector: string): number | undefined => {
    const rule = tokens.split('}').find((candidate) => candidate.split('{')[0].split(',').some((part) => part.trim() === selector));
    const height = rule?.match(/--grid-row-height:\s*(\d+)px/);
    return height ? Number(height[1]) : undefined;
  };
  for (const textSize of ['small', 'default', 'large'] as const) {
    assert.equal(gridRowHeight(textSize, 'comfortable'), declared(`:root[data-text-size='${textSize}']`));
    // A compact rule that names no text size is the default size's.
    assert.equal(
      gridRowHeight(textSize, 'compact'),
      declared(`:root[data-table-density='compact'][data-text-size='${textSize}']`) ?? declared(":root[data-table-density='compact']")
    );
  }
});
