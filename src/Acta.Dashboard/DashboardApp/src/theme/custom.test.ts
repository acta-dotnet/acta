import { test } from 'node:test';
import assert from 'node:assert/strict';
import {
  MAX_CUSTOM_THEMES,
  compareThemeNames,
  draftTheme,
  exportTheme,
  importTheme,
  storedThemes,
  withTheme,
} from './custom.ts';
import { BUILTIN_THEMES, type Theme } from './themes.ts';

const NORD = { name: 'Nord', base: '#1c212b', accent: '#88c0d0' };

function read(theme: Record<string, unknown>, customThemes: readonly Theme[] = [], editingId?: string): Theme {
  return importTheme(JSON.stringify(theme), customThemes, editingId);
}

/** As many custom themes as asked for, each saved under its own name. */
function saved(count: number): Theme[] {
  let themes: Theme[] = [];
  for (let number = 1; number <= count; number++) {
    themes = withTheme(themes, read({ ...NORD, name: `Theme ${number}` }, themes));
  }
  return themes;
}

test('a name, a base and an accent make a theme', () => {
  assert.deepEqual(read(NORD), {
    id: 'custom-1',
    name: 'Nord',
    scheme: 'dark',
    base: '#1c212b',
    accents: [{ name: '#88c0d0', color: '#88c0d0' }],
    custom: true,
  });
});

test('the base decides the scheme, whatever the file says', () => {
  assert.equal(read({ ...NORD, scheme: 'light' }).scheme, 'dark');
  assert.equal(read({ ...NORD, base: '#f4eee2', accent: '#3b332b', scheme: 'dark' }).scheme, 'light');
});

test('a colour is read as #rrggbb, from three digits or six and in either case', () => {
  const theme = read({ ...NORD, base: ' #123 ', accents: ['#ABCDEF', { color: '#9cf' }] });
  assert.equal(theme.base, '#112233');
  assert.deepEqual(theme.accents.map((accent) => accent.color), ['#abcdef', '#99ccff']);
});

test('what cannot be read as a theme is refused with the field it fails on', () => {
  for (const [json, message] of [
    ['{', /^Not valid JSON\. /],
    ['[]', /^A theme is one JSON object\.$/],
    ['"Nord"', /^A theme is one JSON object\.$/],
    [JSON.stringify({ base: '#1c212b', accent: '#88c0d0' }), /^Give the theme a "name"\.$/],
    [JSON.stringify({ ...NORD, name: '   ' }), /^Give the theme a "name"\.$/],
    [JSON.stringify({ name: 'Nord', accent: '#88c0d0' }), /^"base" must be a hex color/],
    [JSON.stringify({ ...NORD, base: 'navy' }), /^"base" must be a hex color/],
    [JSON.stringify({ ...NORD, base: '#1c212' }), /^"base" must be a hex color/],
    [JSON.stringify({ name: 'Nord', base: '#1c212b' }), /^Give the theme an "accent", or up to 6 "accents"\.$/],
    [JSON.stringify({ name: 'Nord', base: '#1c212b', accents: [] }), /^Give the theme an "accent"/],
    [JSON.stringify({ ...NORD, accent: 'rgb(1, 2, 3)' }), /^"accent" must be a hex color/],
    [JSON.stringify({ ...NORD, accents: ['#88c0d0', 7] }), /^"accents\[1\]" must be a hex color, or an object with a "color"\.$/],
    [JSON.stringify({ ...NORD, accents: [{ name: 'Frost' }] }), /^"accents\[0\]\.color" must be a hex color/],
    [JSON.stringify({ ...NORD, accents: [{ color: '#88c0d0', cta: 'blue' }] }), /^"accents\[0\]\.cta" must be a hex color/],
    [JSON.stringify({ ...NORD, accents: [{ color: '#88c0d0', ctaInk: 1 }] }), /^"accents\[0\]\.ctaInk" must be a hex color/],
    ...['ink', 'surface', 'sidebar', 'ok', 'warn', 'bad', 'badBg', 'run', 'held'].map(
      (field) => [JSON.stringify({ ...NORD, [field]: 'url(x)' }), new RegExp(`^"${field}" must be a hex color`)] as const,
    ),
  ] as const) {
    assert.throws(() => importTheme(json, []), { message }, json);
  }
});

test('an optional colour that would not read on the theme is left out, and the theme is kept', () => {
  const theme = read({
    ...NORD,
    ink: '#3a4150',
    surface: '#f0f0f0',
    sidebar: '#ffffff',
    ok: '#1f3a2e',
    warn: '#ebcb8b',
    bad: '#3d2020',
    badBg: '#8a8a8a',
    run: '#88c0d0',
    held: '#2b2440',
  });
  assert.deepEqual(theme, {
    id: 'custom-1',
    name: 'Nord',
    scheme: 'dark',
    base: '#1c212b',
    accents: [{ name: '#88c0d0', color: '#88c0d0' }],
    warn: '#ebcb8b',
    run: '#88c0d0',
    custom: true,
  });
});

test('a colour that reads is kept: a surface of the theme\'s scheme, an ink, a status, a trouble tint', () => {
  const colors = { surface: '#232a36', sidebar: '#151920', ink: '#e5e9f0', ok: '#a3be8c', bad: '#f08a92', badBg: '#2e1a1c' };
  const theme = read({ ...NORD, ...colors });
  for (const [field, color] of Object.entries(colors)) {
    assert.equal(theme[field as keyof typeof colors], color, field);
  }
});

test('an ink has to read on the surface as well as on the base', () => {
  // 5.1:1 on the base and 4.0:1 on the lighter surface.
  assert.equal(read({ ...NORD, surface: '#2b3340', ink: '#8791a3' }).ink, undefined);
  assert.equal(read({ ...NORD, ink: '#8791a3' }).ink, '#8791a3');
});

test('an accent keeps its own fill and label only where the label reads on the fill', () => {
  const accents = [
    { name: 'Pair', color: '#88c0d0', cta: '#88c0d0', ctaInk: '#1c212b' },
    { name: 'Unreadable pair', color: '#88c0d0', cta: '#3b5c66', ctaInk: '#4b6c76' },
    { name: 'Fill alone', color: '#88c0d0', cta: '#2f4a52' },
    { name: 'Pale fill alone', color: '#88c0d0', cta: '#c8e4ec' },
    { name: 'Label alone', color: '#88c0d0', ctaInk: '#ffffff' },
  ];
  assert.deepEqual(read({ ...NORD, accents }).accents, [
    { name: 'Pair', color: '#88c0d0', cta: '#88c0d0', ctaInk: '#1c212b' },
    // The fill carries the stylesheet's own label, so it stays without the one it came with.
    { name: 'Unreadable pair', color: '#88c0d0', cta: '#3b5c66' },
    { name: 'Fill alone', color: '#88c0d0', cta: '#2f4a52' },
    { name: 'Pale fill alone', color: '#88c0d0' },
    { name: 'Label alone', color: '#88c0d0' },
  ]);
});

test('names, accents and the radius are held to their limits', () => {
  const theme = read({
    ...NORD,
    name: `  ${'n'.repeat(31)}\u{1F3A8}tail  `,
    accents: ['#111111', '#222222', '#333333', '#444444', '#555555', '#666666', '#777777', { color: '#88c0d0', name: 'a'.repeat(40) }],
    radius: 40.6,
    font: 'serif',
  });
  // Thirty-two characters, the last of them whole.
  assert.equal(theme.name, `${'n'.repeat(31)}\u{1F3A8}`);
  assert.equal(theme.accents.length, 6);
  assert.equal(theme.radius, 16);
  assert.equal(theme.font, 'serif');

  assert.equal(read({ ...NORD, accents: [{ color: '#88c0d0', name: ` ${'a'.repeat(40)} ` }] }).accents[0].name, 'a'.repeat(24));
  assert.equal(read({ ...NORD, accents: [{ color: '#88c0d0', name: '  ' }] }).accents[0].name, '#88c0d0');
  assert.equal(read({ ...NORD, radius: -3 }).radius, 0);
  assert.equal(read({ ...NORD, radius: 5.5 }).radius, 6);
  assert.equal(read({ ...NORD, radius: '6' }).radius, undefined);
  assert.equal(read({ ...NORD, font: 'comic' }).font, undefined);
});

test('a built-in theme\'s name takes a number, in whatever case it is written', () => {
  assert.equal(read({ ...NORD, name: 'Korita' }).name, 'Korita 2');
  assert.equal(read({ ...NORD, name: 'korita' }).name, 'korita 2');
  assert.equal(read({ ...NORD, name: 'ČRNA PRST' }).name, 'ČRNA PRST 2');

  const second = read({ ...NORD, name: 'Korita' });
  assert.equal(read({ ...NORD, name: 'Korita' }, [second]).name, 'Korita 3');
});

test('a name that differs from a built-in one by a letter is its own name', () => {
  // č is a letter of its own, so Soca is not Soča.
  assert.equal(read({ ...NORD, name: 'Soca' }).name, 'Soca');
  assert.equal(read({ ...NORD, name: 'Crna prst' }).name, 'Crna prst');
});

test('a theme imported under a custom theme\'s name takes that theme\'s place', () => {
  const first = read(NORD);
  const again = read({ ...NORD, name: 'NORD', accent: '#bf616a' }, [first]);
  assert.equal(again.id, first.id);
  assert.deepEqual(withTheme([first], again), [again]);
});

test('an edited theme keeps its id under a new name, and takes the place of a theme it is renamed onto', () => {
  const themes = saved(2);
  const [first, second] = themes;

  const renamed = read({ ...NORD, name: 'Aurora' }, themes, first.id);
  assert.equal(renamed.id, first.id);
  assert.deepEqual(withTheme(themes, renamed).map((theme) => theme.name), ['Theme 2', 'Aurora']);

  const onto = read({ ...NORD, name: second.name }, themes, first.id);
  assert.equal(onto.id, first.id);
  assert.deepEqual(withTheme(themes, onto), [onto]);

  // Its own name is free to it: a theme edited under a built-in's name keeps the number it had.
  const numbered = read({ ...NORD, name: 'Korita' }, []);
  assert.equal(read({ ...NORD, name: 'Korita' }, [numbered], numbered.id).name, 'Korita 2');
});

test('an import takes the first free custom id, and never the id a file carries', () => {
  const themes = saved(3);
  assert.deepEqual(themes.map((theme) => theme.id), ['custom-1', 'custom-2', 'custom-3']);
  assert.equal(read({ ...NORD, name: 'Fourth', id: 'kras' }, themes).id, 'custom-4');
  assert.equal(read({ ...NORD, name: 'Again' }, [themes[0], themes[2]]).id, 'custom-2');
});

test('a browser keeps so many custom themes and no more', () => {
  const themes = saved(MAX_CUSTOM_THEMES);
  assert.throws(
    () => read({ ...NORD, name: 'One more' }, themes),
    { message: `${MAX_CUSTOM_THEMES} custom themes is the most a browser keeps. Remove one first.` },
  );
  // An edit and a replacement add none.
  assert.equal(read({ ...NORD, name: 'Edited' }, themes, themes[0].id).id, themes[0].id);
  assert.equal(read({ ...NORD, name: themes[5].name }, themes).id, themes[5].id);
});

test('an exported theme is read back as the same theme', () => {
  const theme = read({
    name: 'Aurora',
    base: '#f4eee2',
    surface: '#f8f3e9',
    sidebar: '#e7dfd0',
    ink: '#2c241c',
    font: 'serif',
    radius: 6,
    ok: '#2c5b43',
    bad: '#751b1c',
    badBg: '#ecd6d2',
    accents: [{ name: 'Umber', color: '#3b332b' }, '#7e500e', { name: 'Petrol', color: '#2b5570', cta: '#2b5570', ctaInk: '#f8f3e9' }],
  });
  assert.deepEqual(importTheme(exportTheme(theme), [theme], theme.id), theme);

  const exported = JSON.parse(exportTheme(theme));
  assert.equal('id' in exported || 'scheme' in exported || 'custom' in exported, false);
  // An accent with no name is its colour alone.
  assert.deepEqual(exported.accents[1], '#7e500e');

  // An unnamed accent keeps a fill and a label of its own.
  const filled = read({ ...NORD, accents: [{ color: '#ffffff', cta: '#ffffff', ctaInk: '#000000' }] });
  assert.deepEqual(filled.accents, [{ name: '#ffffff', color: '#ffffff', cta: '#ffffff', ctaInk: '#000000' }]);
  assert.deepEqual(importTheme(exportTheme(filled), [filled], filled.id), filled);
});

test('a new theme starts from the theme on screen, under a name no theme has', () => {
  const [, , korita] = BUILTIN_THEMES;
  assert.equal(JSON.parse(draftTheme(korita, [])).name, 'Korita 2');

  const second = importTheme(draftTheme(korita, []), []);
  assert.equal(second.name, 'Korita 2');
  assert.equal(JSON.parse(draftTheme(korita, [second])).name, 'Korita 3');
  assert.equal(JSON.parse(draftTheme(second, [second])).name, 'Korita 3');
  // The draft is the source theme in everything but its name.
  assert.deepEqual({ ...second, name: korita.name, id: korita.id, custom: undefined }, { ...korita, custom: undefined });
});

test('a numbered name stays within the limit, so a draft is never read back as the theme it came from', () => {
  const long = read({ ...NORD, name: 'A theme whose name is as long as' });
  assert.equal([...long.name].length, 32);
  const draft = importTheme(draftTheme(long, [long]), [long]);
  assert.equal(draft.name, 'A theme whose name is as long 2');
  assert.notEqual(draft.id, long.id);

  // A built-in name padded with characters a reader does not see is still that name.
  const padded = importTheme(JSON.stringify({ ...NORD, name: `Korita${'\u200b'.repeat(26)}` }), []);
  assert.ok([...padded.name].length <= 32);
  assert.ok(padded.name.endsWith(' 2'));
});

test('stored themes are read by the import rules, and one that fails them is left out', () => {
  const nord = read(NORD);
  const stored = [
    nord,
    null,
    'theme',
    { ...nord, id: 'custom-2', name: 'No base', base: undefined },
    { ...nord, id: 'custom-3', name: 'Bad accent', accents: [{ name: 'x', color: 'javascript:alert(1)' }] },
    { ...nord, id: 'custom-4', name: 'Bad ink', ink: 'red; background: url(x)' },
    { ...nord, id: 'kras', name: 'Not custom' },
    { ...nord, id: 'custom-first', name: 'Not numbered' },
    { ...nord, name: 'Same id' },
    { ...nord, id: 7, name: 'No id' },
    { ...nord, id: 'custom-9', name: 'Repaired', surface: '#ffffff' },
  ];
  assert.deepEqual(storedThemes(stored), [nord, { ...nord, id: 'custom-9', name: 'Repaired' }]);
  assert.deepEqual(storedThemes('[]'), []);
  assert.deepEqual(storedThemes(undefined), []);
  assert.equal(storedThemes(Array.from({ length: 40 }, (_, index) => ({ ...nord, id: `custom-${index + 1}` }))).length, MAX_CUSTOM_THEMES);
});

test('custom themes sort as a Slovenian reader expects', () => {
  const names = ['Zarja', 'nord 10', 'Čaj', 'Cvet', 'Nord 2', 'Šum', 'Sava'];
  const sorted = names.map((name) => read({ ...NORD, name })).sort(compareThemeNames).map((theme) => theme.name);
  assert.deepEqual(sorted, ['Cvet', 'Čaj', 'Nord 2', 'nord 10', 'Sava', 'Šum', 'Zarja']);
});
