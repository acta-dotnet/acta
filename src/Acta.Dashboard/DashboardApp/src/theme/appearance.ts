import { writable } from 'svelte/store';
import {
  buildAccentTokens,
  MANAGED_ACCENT_TOKENS,
  type AccentId,
} from './accents.ts';
import { THEME_METADATA, THEMES, type ThemeId } from './themes.ts';

export type TextSize = 'small' | 'default' | 'large';

export type TableDensity = 'comfortable' | 'compact';

/** How a time reads: as its distance from now, or written out in UTC or in the browser's zone. */
export type Timestamps = 'relative' | 'utc' | 'local';

/** A concrete theme, or 'system' which follows the OS light/dark preference. */
export type ThemeChoice = ThemeId | 'system';

export interface AppearanceSettings {
  version: 2;
  theme: ThemeChoice;
  accent: AccentId;
  textSize: TextSize;
  tableDensity: TableDensity;
  timestamps: Timestamps;
}

export const DEFAULT_APPEARANCE: AppearanceSettings = {
  version: 2,
  theme: 'system',
  accent: 'emerald',
  textSize: 'default',
  tableDensity: 'comfortable',
  timestamps: 'relative',
};

// No swatch here: it depends on the active theme, so the menu resolves it per render via
// accentSwatch(id, theme).
export const ACCENTS: ReadonlyArray<{
  id: AccentId;
  label: string;
}> = [
  { id: 'emerald', label: 'Emerald' },
  { id: 'graphite', label: 'Graphite' },
  { id: 'cobalt', label: 'Cobalt' },
  { id: 'indigo', label: 'Indigo' },
  { id: 'violet', label: 'Violet' },
  { id: 'amber', label: 'Amber' },
];

export const TEXT_SIZES: ReadonlyArray<{
  id: TextSize;
  label: string;
}> = [
  { id: 'small', label: 'Small' },
  { id: 'default', label: 'Default' },
  { id: 'large', label: 'Large' },
];

export const TABLE_DENSITIES: ReadonlyArray<{
  id: TableDensity;
  label: string;
}> = [
  { id: 'comfortable', label: 'Comfortable' },
  { id: 'compact', label: 'Compact' },
];

export const TIMESTAMPS: ReadonlyArray<{
  id: Timestamps;
  label: string;
}> = [
  { id: 'relative', label: 'Relative' },
  { id: 'utc', label: 'UTC' },
  { id: 'local', label: 'Local' },
];

const STORAGE_KEY = 'acta-appearance-v2';

function safeGet(key: string): string | null {
  try {
    return localStorage.getItem(key);
  } catch {
    return null;
  }
}

function safeSet(key: string, value: string): void {
  try {
    localStorage.setItem(key, value);
  } catch {
    // The in-memory setting still applies for this browser session.
  }
}

function isThemeChoice(value: unknown): value is ThemeChoice {
  return value === 'system' || THEMES.some((theme) => theme.id === value);
}

const prefersDark = typeof matchMedia === 'undefined' ? null : matchMedia('(prefers-color-scheme: dark)');

export function resolveTheme(choice: ThemeChoice): ThemeId {
  return choice === 'system' ? (prefersDark?.matches !== false ? 'graphite' : 'light') : choice;
}

function isAccentId(value: unknown): value is AccentId {
  return ACCENTS.some((accent) => accent.id === value);
}

function isTextSize(value: unknown): value is TextSize {
  return value === 'small' || value === 'default' || value === 'large';
}

function isTableDensity(value: unknown): value is TableDensity {
  return value === 'comfortable' || value === 'compact';
}

function isTimestamps(value: unknown): value is Timestamps {
  return value === 'relative' || value === 'utc' || value === 'local';
}

/** Each stored field is read on its own: one that is missing or unknown takes its default and the rest are kept. */
export function loadAppearance(): AppearanceSettings {
  let stored: Record<string, unknown> = {};
  try {
    const parsed: unknown = JSON.parse(safeGet(STORAGE_KEY) ?? '{}');
    if (typeof parsed === 'object' && parsed !== null) stored = parsed as Record<string, unknown>;
  } catch {
    // Unparseable settings fall back to the defaults below.
  }

  return {
    version: 2,
    theme: isThemeChoice(stored.theme) ? stored.theme : DEFAULT_APPEARANCE.theme,
    accent: isAccentId(stored.accent) ? stored.accent : DEFAULT_APPEARANCE.accent,
    textSize: isTextSize(stored.textSize) ? stored.textSize : DEFAULT_APPEARANCE.textSize,
    tableDensity: isTableDensity(stored.tableDensity) ? stored.tableDensity : DEFAULT_APPEARANCE.tableDensity,
    timestamps: isTimestamps(stored.timestamps) ? stored.timestamps : DEFAULT_APPEARANCE.timestamps,
  };
}

const initialAppearance = loadAppearance();

export const appearance = writable<AppearanceSettings>(initialAppearance);

function applyAppearance(settings: AppearanceSettings): void {
  if (typeof document === 'undefined') {
    return;
  }

  const theme = resolveTheme(settings.theme);
  const root = document.documentElement;
  root.dataset.theme = theme;
  root.dataset.accent = settings.accent;
  root.dataset.textSize = settings.textSize;
  root.dataset.tableDensity = settings.tableDensity;
  root.dataset.timestamps = settings.timestamps;
  root.style.colorScheme = THEME_METADATA[theme].scheme;

  const accentTokens = buildAccentTokens(settings.accent, theme);
  for (const token of MANAGED_ACCENT_TOKENS) {
    const value = accentTokens[token];
    if (value) {
      root.style.setProperty(token, value);
    } else {
      root.style.removeProperty(token);
    }
  }
}

appearance.subscribe((settings) => {
  applyAppearance(settings);
  safeSet(STORAGE_KEY, JSON.stringify(settings));
});

// Re-emit on OS preference change so a 'system' choice re-resolves (and dependents re-render).
prefersDark?.addEventListener('change', () => {
  appearance.update((current) => ({ ...current }));
});

export function setTheme(theme: ThemeChoice): void {
  appearance.update((current) => ({ ...current, theme }));
}

/** Turned off, Match OS leaves the theme on screen as the stored choice, so nothing changes at that moment. */
export function setMatchOs(on: boolean): void {
  appearance.update((current) => ({ ...current, theme: on ? 'system' : resolveTheme(current.theme) }));
}

export function setAccent(accent: AccentId): void {
  appearance.update((current) => ({ ...current, accent }));
}

export function setTextSize(textSize: TextSize): void {
  appearance.update((current) => ({ ...current, textSize }));
}

export function setTableDensity(tableDensity: TableDensity): void {
  appearance.update((current) => ({ ...current, tableDensity }));
}

export function setTimestamps(timestamps: Timestamps): void {
  appearance.update((current) => ({ ...current, timestamps }));
}

export function resetAppearance(): void {
  appearance.set(DEFAULT_APPEARANCE);
}

/** A table row's height in CSS pixels: what --grid-row-height holds in tokens.css for the same two settings. */
export function gridRowHeight(textSize: TextSize, tableDensity: TableDensity): number {
  const comfortable = textSize === 'small' ? 38 : textSize === 'large' ? 50 : 44;
  return tableDensity === 'compact' ? comfortable - 6 : comfortable;
}
