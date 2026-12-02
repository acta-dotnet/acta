import { test } from 'node:test';
import assert from 'node:assert/strict';
import { ACCENTS } from './appearance.ts';
import {
  MANAGED_ACCENT_TOKENS,
  accentSwatch,
  buildAccentTokens,
  contrastRatio,
} from './accents.ts';
import { THEMES, THEME_METADATA } from './themes.ts';

test('the curated accents are six, Emerald first', () => {
  assert.deepEqual(ACCENTS.map((accent) => accent.id), ['emerald', 'graphite', 'cobalt', 'indigo', 'violet', 'amber']);
});

test('every accent emits exactly the managed accent tokens in every theme', () => {
  for (const theme of THEMES) {
    for (const accent of ACCENTS) {
      assert.deepEqual(
        Object.keys(buildAccentTokens(accent.id, theme.id)),
        [...MANAGED_ACCENT_TOKENS],
        `${theme.id}/${accent.id}`,
      );
    }
  }
});

test('a filled control carries its text at WCAG AA in every theme', () => {
  for (const theme of THEMES) {
    for (const accent of ACCENTS) {
      const tokens = buildAccentTokens(accent.id, theme.id);
      const ratio = contrastRatio(tokens['--accent-solid'], tokens['--on-accent']);
      assert.ok(ratio >= 4.5, `${theme.id}/${accent.id} filled control ${ratio.toFixed(2)}`);
    }
  }
});

test('accent text and focus colors meet WCAG AA on every theme surface', () => {
  for (const theme of THEMES) {
    const { background, panel, panelSubtle, sidebar } = THEME_METADATA[theme.id];
    for (const accent of ACCENTS) {
      const accentText = buildAccentTokens(accent.id, theme.id)['--accent'];
      for (const surface of [background, panel, panelSubtle, sidebar]) {
        const ratio = contrastRatio(accentText, surface);
        assert.ok(ratio >= 4.5, `${theme.id}/${accent.id} on ${surface} ${ratio.toFixed(2)}`);
      }
    }
  }
});

test('theme text meets WCAG AA on every theme surface', () => {
  for (const theme of THEMES) {
    const { background, panel, panelSubtle, sidebar, ink, muted } = THEME_METADATA[theme.id];
    for (const surface of [background, panel, panelSubtle, sidebar]) {
      assert.ok(contrastRatio(ink, surface) >= 7, `${theme.id} ink on ${surface}`);
      assert.ok(contrastRatio(muted, surface) >= 4.5, `${theme.id} muted on ${surface}`);
    }
  }
});

test('status colours read as text on every surface, and carry text when filled', () => {
  for (const theme of THEMES) {
    const { background, panel, panelSubtle, status } = THEME_METADATA[theme.id];
    for (const [name, tokens] of Object.entries(status)) {
      for (const surface of [background, panel, panelSubtle]) {
        assert.ok(contrastRatio(tokens.foreground, surface) >= 4.5, `${theme.id}/${name} on ${surface}`);
      }
      assert.ok(contrastRatio(tokens.foreground, tokens.onFill) >= 4.5, `${theme.id}/${name} filled`);
    }
  }
});

test('the picker swatch is the accent that theme renders', () => {
  assert.equal(accentSwatch('cobalt', 'graphite'), buildAccentTokens('cobalt', 'graphite')['--accent']);
  assert.equal(accentSwatch('cobalt', 'paper'), '#2f5268');
});

test('Paper maps every accent to a warm ink with a parchment label, never white', () => {
  for (const accent of ACCENTS) {
    const tokens = buildAccentTokens(accent.id, 'paper');
    assert.equal(tokens['--on-accent'], '#f6f2e9', accent.id);
    assert.equal(tokens['--accent-solid'], tokens['--accent'], accent.id);
  }
});
