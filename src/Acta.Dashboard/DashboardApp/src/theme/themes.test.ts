import { readFileSync } from 'node:fs';
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { buildAccentTokens } from './accents.ts';
import { THEMES, THEME_METADATA } from './themes.ts';

const css = readFileSync(new URL('../design/tokens.css', import.meta.url), 'utf8');

function themeCssBlock(theme: string): string {
  const pattern = new RegExp(`:root\\[data-theme='${theme}'\\] \\{([\\s\\S]*?)\\n\\}`);
  const match = css.match(pattern);
  assert.ok(match, `missing complete CSS block for ${theme}`);
  return match[1];
}

function declares(block: string, token: string, value: string, where: string): void {
  const escaped = value.replace(/[#().]/g, '\\$&');
  assert.match(block, new RegExp(`${token}:\\s*${escaped};`), where);
}

test('theme metadata stays aligned with the complete CSS theme definitions', () => {
  for (const theme of THEMES) {
    const block = themeCssBlock(theme.id);
    const colors = THEME_METADATA[theme.id];
    const expected = {
      'color-scheme': colors.scheme,
      '--bg': colors.background,
      '--panel': colors.panel,
      '--panel-subtle': colors.panelSubtle,
      '--sidebar': colors.sidebar,
      '--ink': colors.ink,
      '--muted': colors.muted,
      '--ok': colors.status.ok.foreground,
      '--warn': colors.status.warn.foreground,
      '--bad': colors.status.bad.foreground,
      '--held': colors.status.held.foreground,
      '--run': colors.status.run.foreground,
      '--on-ok': colors.status.ok.onFill,
      '--on-warn': colors.status.warn.onFill,
      '--on-bad': colors.status.bad.onFill,
      '--on-held': colors.status.held.onFill,
      '--on-run': colors.status.run.onFill,
    };

    for (const [token, value] of Object.entries(expected)) {
      declares(block, token, value, `${theme.id}/${token}`);
    }
  }
});

test('each CSS theme block carries the Emerald accent, so a page is coloured before its script runs', () => {
  for (const theme of THEMES) {
    const block = themeCssBlock(theme.id);
    for (const [token, value] of Object.entries(buildAccentTokens('emerald', theme.id))) {
      declares(block, token, value, `${theme.id}/${token}`);
    }
  }
});

test('a page with no theme attribute takes Graphite', () => {
  assert.ok(css.includes(":root:not([data-theme]),\n:root[data-theme='graphite'] {".replace(/\n/g, css.includes('\r\n') ? '\r\n' : '\n')));
});
