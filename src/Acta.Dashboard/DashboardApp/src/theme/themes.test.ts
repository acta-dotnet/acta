import { readFileSync } from 'node:fs';
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { contrastRatio, importTheme, exportTheme } from './custom.ts';
import { BUILTIN_THEMES, SCHEME_DEFAULTS, THEME_COLORS, type Theme } from './themes.ts';

const css = readFileSync(new URL('../design/tokens.css', import.meta.url), 'utf8').replace(/\r\n/g, '\n');

/** The declarations of the stylesheet's first rule with exactly this selector. */
function block(selector: string): string {
  const start = css.indexOf(`\n${selector} {\n`);
  assert.notEqual(start, -1, `no rule for ${selector}`);
  return css.slice(start, css.indexOf('\n}\n', start));
}

const schemeBlocks = { dark: block(':root'), light: block(":root[data-scheme='light']") };

/** What the stylesheet gives a theme of this scheme for a colour the theme does not name. */
function fallback(scheme: Theme['scheme'], token: string, input: string): string {
  const match = schemeBlocks[scheme].match(new RegExp(`${token}: var\\(${input}, (#[0-9a-f]{6})\\);`));
  assert.ok(match, `${scheme} ${token} names no fallback colour`);
  return match[1];
}

test('the built-in themes are three dark ones, then three light ones', () => {
  assert.deepEqual(BUILTIN_THEMES.map((theme) => theme.scheme), ['dark', 'dark', 'dark', 'light', 'light', 'light']);
  assert.equal(new Set(BUILTIN_THEMES.map((theme) => theme.id)).size, BUILTIN_THEMES.length);
  assert.equal(new Set(BUILTIN_THEMES.map((theme) => theme.name)).size, BUILTIN_THEMES.length);
});

// Only these two: an input the stylesheet declared would stay behind when a theme that does not name it is applied.
test('the stylesheet\'s own base and accent are the first built-in theme\'s, so its tokens resolve before any script runs', () => {
  const [first] = BUILTIN_THEMES;
  assert.equal(first.scheme, 'dark');
  assert.match(schemeBlocks.dark, new RegExp(`--t-base: ${first.base};`));
  assert.match(schemeBlocks.dark, new RegExp(`--t-accent: ${first.accents[0].color};`));
});

test('the stylesheet reads every input a theme sets', () => {
  for (const input of ['--t-base', '--t-accent', '--t-radius', '--t-cta', '--t-cta-ink', ...Object.values(THEME_COLORS)]) {
    assert.match(css, new RegExp(`var\\(${input}[,)]`), input);
  }
});

test('the defaults the import rules and the picker read are the stylesheet\'s', () => {
  for (const scheme of ['dark', 'light'] as const) {
    assert.equal(SCHEME_DEFAULTS[scheme].ink, fallback(scheme, '--ink', '--t-ink'), `${scheme} ink`);
    assert.equal(SCHEME_DEFAULTS[scheme].bad, fallback(scheme, '--bad', '--t-bad'), `${scheme} bad`);
    assert.equal(SCHEME_DEFAULTS[scheme].ctaInk, fallback(scheme, '--on-accent', '--t-cta-ink'), `${scheme} ctaInk`);
  }
});

test('a built-in theme passes the rules an imported theme is read by, with nothing dropped', () => {
  for (const theme of BUILTIN_THEMES) {
    // An import takes a custom id, and cannot take a built-in theme's name.
    const expected = { ...theme, id: 'custom-1', name: `${theme.name} 2`, custom: true };
    assert.deepEqual(importTheme(exportTheme(theme), []), expected, theme.id);
  }
});

test('a built-in theme\'s text reads on its own surfaces', () => {
  for (const theme of BUILTIN_THEMES) {
    const grounds = [theme.base, theme.surface, theme.sidebar];
    for (const ground of grounds) {
      assert.ok(contrastRatio(theme.ink, ground) >= 7, `${theme.id} ink on ${ground}`);
      for (const accent of theme.accents) {
        assert.ok(contrastRatio(accent.color, ground) >= 4.5, `${theme.id}/${accent.name} on ${ground}`);
      }
    }
  }
});

test('a status colour reads as text on a built-in theme\'s canvas and panels, named by the theme or not', () => {
  for (const theme of BUILTIN_THEMES as readonly Theme[]) {
    for (const status of ['ok', 'warn', 'bad', 'run', 'held'] as const) {
      const color = theme[status] ?? fallback(theme.scheme, `--${status}`, `--t-${status}`);
      for (const ground of [theme.base, theme.surface!]) {
        assert.ok(contrastRatio(color, ground) >= 4.5, `${theme.id} ${status} on ${ground}`);
      }
    }
  }
});

test('an accent that names its own fill names a label that reads on it', () => {
  for (const theme of BUILTIN_THEMES as readonly Theme[]) {
    for (const accent of theme.accents) {
      if (accent.cta === undefined) continue;
      assert.ok(accent.ctaInk !== undefined && contrastRatio(accent.ctaInk, accent.cta) >= 4.5, `${theme.id}/${accent.name}`);
    }
  }
});
