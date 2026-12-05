import { readFileSync } from 'node:fs';
import { afterEach, test } from 'node:test';
import assert from 'node:assert/strict';
import { get } from 'svelte/store';
import {
  accentIndex,
  activeTheme,
  appearance,
  defaultAppearance,
  gridRowHeight,
  loadAppearance,
  removeCustomTheme,
  resetAppearance,
  saveCustomTheme,
  setAccent,
  setTheme,
} from './appearance.ts';
import { importTheme } from './custom.ts';
import { BUILTIN_THEMES } from './themes.ts';

const KEY = 'acta-appearance-v2';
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

const nord = importTheme('{"name":"Nord","base":"#1c212b","accents":["#88c0d0","#bf616a"]}', []);

afterEach(() => {
  Reflect.deleteProperty(globalThis, 'localStorage');
  appearance.set(defaultAppearance());
});

test('a browser that stored nothing starts on the first built-in theme', () => {
  installStorage();
  assert.deepEqual(loadAppearance(), {
    themeId: 'crna-prst',
    accentByTheme: {},
    customThemes: [],
    textSize: 'default',
    tableDensity: 'comfortable',
    timestamps: 'relative',
  });
});

test('only a browser that stored nothing takes its theme from the OS', () => {
  installStorage();
  Object.defineProperty(globalThis, 'matchMedia', {
    configurable: true,
    value: (query: string) => ({ matches: query === '(prefers-color-scheme: light)' }),
  });
  try {
    assert.equal(loadAppearance().themeId, 'triglav');
    for (const stored of ['{', '"kras"', '[]', '{"themeId":7}', '{"textSize":"large"}']) {
      records.set(KEY, stored);
      assert.equal(loadAppearance().themeId, 'crna-prst', stored);
    }
    records.set(KEY, '{"themeId":"soca"}');
    assert.equal(loadAppearance().themeId, 'soca');
  } finally {
    Reflect.deleteProperty(globalThis, 'matchMedia');
  }
});

test('valid persisted settings', () => {
  installStorage();
  const stored = {
    themeId: nord.id,
    accentByTheme: { kras: 2, [nord.id]: 1 },
    customThemes: [nord],
    textSize: 'large',
    tableDensity: 'compact',
    timestamps: 'utc',
  };
  records.set(KEY, JSON.stringify(stored));
  assert.deepEqual(loadAppearance(), stored);
});

test('a field that is unknown or missing takes its default, and the others are kept', () => {
  installStorage();
  for (const [stored, expected] of [
    [{ themeId: 'jadran', textSize: 'huge' }, { themeId: 'jadran' }],
    [{ themeId: 7, textSize: 'small' }, { textSize: 'small' }],
    [{ tableDensity: 'dense', timestamps: 'local' }, { timestamps: 'local' }],
    [{ tableDensity: 'compact', timestamps: 'zulu' }, { tableDensity: 'compact' }],
    [{ themeId: 'kras', accentByTheme: 'first', customThemes: {} }, { themeId: 'kras' }],
  ] as const) {
    records.set(KEY, JSON.stringify(stored));
    assert.deepEqual(loadAppearance(), { ...defaultAppearance(), ...expected });
  }
});

for (const [name, value] of [
  ['invalid JSON', '{'],
  ['not an object', '"kras"'],
  ['null', 'null'],
] as const) {
  test(`stored settings that are ${name} are read as none`, () => {
    installStorage();
    records.set(KEY, value);
    assert.deepEqual(loadAppearance(), defaultAppearance());
  });
}

test('settings stored before themes were data keep what still reads, on the first built-in theme', () => {
  installStorage();
  records.set(KEY, JSON.stringify({ version: 2, theme: 'paper', accent: 'violet', textSize: 'large', timestamps: 'utc' }));
  assert.deepEqual(loadAppearance(), { ...defaultAppearance(), textSize: 'large', timestamps: 'utc' });
});

test('storage unavailable', () => {
  Object.defineProperty(globalThis, 'localStorage', {
    configurable: true,
    value: {
      getItem: () => { throw new Error('unavailable'); },
      setItem: () => { throw new Error('unavailable'); },
    },
  });
  assert.deepEqual(loadAppearance(), defaultAppearance());
  assert.doesNotThrow(() => resetAppearance());
});

test('a stored id that names no theme shows the first built-in', () => {
  installStorage();
  records.set(KEY, JSON.stringify({ themeId: 'custom-4', accentByTheme: { 'custom-4': 1 } }));
  const settings = loadAppearance();
  assert.equal(activeTheme(settings), BUILTIN_THEMES[0]);
  assert.equal(accentIndex(settings, activeTheme(settings)), 0);
  // The accent of a theme that is gone is not kept for whichever theme takes its id next.
  assert.deepEqual(settings.accentByTheme, {});
});

test('a stored custom theme that cannot be read is left out, and the rest load', () => {
  installStorage();
  records.set(KEY, JSON.stringify({
    themeId: nord.id,
    customThemes: [{ id: 'custom-7', name: 'Broken', base: 'navy', accents: ['#88c0d0'] }, nord],
  }));
  const settings = loadAppearance();
  assert.deepEqual(settings.customThemes, [nord]);
  assert.equal(activeTheme(settings).id, nord.id);
});

test('an accent a theme does not have shows its first, and a stored place that is no place is dropped', () => {
  installStorage();
  records.set(KEY, JSON.stringify({ themeId: 'korita', accentByTheme: { korita: 3, kras: -1, soca: 1.5, jadran: '2', triglav: 4 } }));
  const settings = loadAppearance();
  assert.deepEqual(settings.accentByTheme, { korita: 3, triglav: 4 });
  // Wild Lake has three accents.
  assert.equal(accentIndex(settings, activeTheme(settings)), 0);
  assert.equal(accentIndex(settings, BUILTIN_THEMES[3]), 4);
});

test('each theme keeps the accent chosen for it', () => {
  installStorage();
  setTheme('jadran');
  setAccent(2);
  setTheme('kras');
  setAccent(1);
  const settings = get(appearance);
  assert.deepEqual(settings.accentByTheme, { jadran: 2, kras: 1 });
  assert.equal(accentIndex(settings, activeTheme(settings)), 1);
  setTheme('jadran');
  assert.equal(accentIndex(get(appearance), activeTheme(get(appearance))), 2);
  assert.deepEqual(JSON.parse(records.get(KEY)!).accentByTheme, { jadran: 2, kras: 1 });
});

test('a saved custom theme is shown, and removing the theme on screen shows the first built-in', () => {
  installStorage();
  saveCustomTheme(nord);
  setAccent(1);
  assert.equal(activeTheme(get(appearance)), nord);
  assert.deepEqual(JSON.parse(records.get(KEY)!).customThemes, [nord]);

  removeCustomTheme(nord.id);
  assert.deepEqual(get(appearance), defaultAppearance());
});

test('removing a custom theme that is not on screen leaves the theme that is', () => {
  installStorage();
  saveCustomTheme(nord);
  setTheme('soca');
  removeCustomTheme(nord.id);
  assert.equal(get(appearance).themeId, 'soca');
  assert.deepEqual(get(appearance).customThemes, []);
});

test('a theme saved onto another custom theme\'s name leaves no accent behind for a later theme', () => {
  installStorage();
  const aurora = importTheme('{"name":"Aurora","base":"#1c212b","accents":["#88c0d0","#bf616a"]}', [nord]);
  saveCustomTheme(nord);
  saveCustomTheme(aurora);
  setAccent(1);
  // Nord, edited, is renamed onto Aurora and takes its place.
  saveCustomTheme({ ...nord, name: 'Aurora' });
  assert.deepEqual(get(appearance).customThemes.map((theme) => theme.id), [nord.id]);
  assert.deepEqual(get(appearance).accentByTheme, {});
});

test('restoring the defaults keeps the custom themes', () => {
  installStorage();
  saveCustomTheme(nord);
  appearance.update((current) => ({ ...current, accentByTheme: { kras: 2 }, textSize: 'large', tableDensity: 'compact', timestamps: 'utc' }));
  resetAppearance();
  assert.deepEqual(get(appearance), defaultAppearance([nord]));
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
