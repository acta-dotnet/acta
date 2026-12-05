import { writable } from 'svelte/store';
import { storedThemes, withTheme } from './custom.ts';
import { BUILTIN_THEMES, THEME_COLORS, type Theme, type ThemeAccent, type ThemeColor } from './themes.ts';

export type TextSize = 'small' | 'default' | 'large';

export type TableDensity = 'comfortable' | 'compact';

/** How a time reads: as its distance from now, or written out in UTC or in the browser's zone. */
export type Timestamps = 'relative' | 'utc' | 'local';

export interface AppearanceSettings {
  /** A built-in theme's id or a custom theme's. One that names no theme shows the first built-in. */
  themeId: string;
  /** The accent each theme shows, by its place in that theme's list. A theme with no entry shows its first. */
  accentByTheme: Readonly<Record<string, number>>;
  customThemes: readonly Theme[];
  textSize: TextSize;
  tableDensity: TableDensity;
  timestamps: Timestamps;
}

/**
 * The settings of a browser that stored none: the first built-in theme, or Triglav Snow where the OS asks for light.
 * Restoring them keeps the custom themes, which are the user's files and not a setting.
 */
export function defaultAppearance(customThemes: readonly Theme[] = []): AppearanceSettings {
  const light = typeof matchMedia !== 'undefined' && matchMedia('(prefers-color-scheme: light)').matches;
  return {
    themeId: light ? 'triglav' : BUILTIN_THEMES[0].id,
    accentByTheme: {},
    customThemes,
    textSize: 'default',
    tableDensity: 'comfortable',
    timestamps: 'relative',
  };
}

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

function isTextSize(value: unknown): value is TextSize {
  return value === 'small' || value === 'default' || value === 'large';
}

function isTableDensity(value: unknown): value is TableDensity {
  return value === 'comfortable' || value === 'compact';
}

function isTimestamps(value: unknown): value is Timestamps {
  return value === 'relative' || value === 'utc' || value === 'local';
}

/** The theme on screen. A stored id that names no theme, as after its theme is removed, shows the first built-in. */
export function activeTheme(settings: AppearanceSettings): Theme {
  return [...BUILTIN_THEMES, ...settings.customThemes].find((theme) => theme.id === settings.themeId) ?? BUILTIN_THEMES[0];
}

/** The place of the accent a theme shows: the chosen one where the theme has it, else its first. */
export function accentIndex(settings: AppearanceSettings, theme: Theme): number {
  const chosen = settings.accentByTheme[theme.id] ?? 0;
  return chosen < theme.accents.length ? chosen : 0;
}

/** The chosen accents of the themes that exist. A removed custom theme's id is given to a later one. */
function accentsOf(value: unknown, customThemes: readonly Theme[]): Record<string, number> {
  const stored = typeof value === 'object' && value !== null ? Object.entries(value) : [];
  return Object.fromEntries(
    stored.filter(
      ([themeId, index]) =>
        Number.isInteger(index) && index >= 0 && [...BUILTIN_THEMES, ...customThemes].some((theme) => theme.id === themeId),
    ),
  );
}

/**
 * Each stored field is read on its own: one that is missing or unknown takes its default and the rest are kept.
 * Only a browser that stored nothing takes its theme from the OS: stored settings that name none show the first built-in.
 */
export function loadAppearance(): AppearanceSettings {
  const raw = safeGet(STORAGE_KEY);
  let stored: Record<string, unknown> = {};
  try {
    const parsed: unknown = JSON.parse(raw ?? '{}');
    if (typeof parsed === 'object' && parsed !== null) stored = parsed as Record<string, unknown>;
  } catch {
    // Unparseable settings fall back to the defaults below.
  }

  const customThemes = storedThemes(stored.customThemes);
  const defaults = defaultAppearance(customThemes);
  return {
    themeId: typeof stored.themeId === 'string' ? stored.themeId : raw === null ? defaults.themeId : BUILTIN_THEMES[0].id,
    accentByTheme: accentsOf(stored.accentByTheme, customThemes),
    customThemes,
    textSize: isTextSize(stored.textSize) ? stored.textSize : defaults.textSize,
    tableDensity: isTableDensity(stored.tableDensity) ? stored.tableDensity : defaults.tableDensity,
    timestamps: isTimestamps(stored.timestamps) ? stored.timestamps : defaults.timestamps,
  };
}

export const appearance = writable<AppearanceSettings>(loadAppearance());

/** Hands tokens.css the theme: its scheme and font as attributes of the root element, its colours as inputs on it. */
function applyTheme(root: HTMLElement, theme: Theme, accent: ThemeAccent): void {
  const inputs: Record<string, string | undefined> = {
    '--t-base': theme.base,
    '--t-accent': accent.color,
    '--t-cta': accent.cta,
    '--t-cta-ink': accent.ctaInk,
    '--t-radius': theme.radius === undefined ? undefined : `${theme.radius}px`,
  };
  for (const [color, input] of Object.entries(THEME_COLORS)) {
    inputs[input] = theme[color as ThemeColor];
  }
  for (const [input, value] of Object.entries(inputs)) {
    if (value === undefined) {
      root.style.removeProperty(input);
    } else {
      root.style.setProperty(input, value);
    }
  }

  root.dataset.theme = theme.id;
  root.dataset.scheme = theme.scheme;
  root.dataset.font = theme.font ?? 'sans';
  root.style.colorScheme = theme.scheme;
}

function applyAppearance(settings: AppearanceSettings): void {
  if (typeof document === 'undefined') {
    return;
  }

  const root = document.documentElement;
  root.dataset.textSize = settings.textSize;
  root.dataset.tableDensity = settings.tableDensity;
  root.dataset.timestamps = settings.timestamps;

  const theme = activeTheme(settings);
  try {
    applyTheme(root, theme, theme.accents[accentIndex(settings, theme)]);
  } catch {
    // A theme that cannot be applied leaves the page on the first built-in, whole, and says nothing.
    applyTheme(root, BUILTIN_THEMES[0], BUILTIN_THEMES[0].accents[0]);
  }
}

appearance.subscribe((settings) => {
  applyAppearance(settings);
  safeSet(STORAGE_KEY, JSON.stringify(settings));
});

// Open tabs follow each other. One that kept its own settings would write them over a theme saved in another.
if (typeof window !== 'undefined') {
  window.addEventListener('storage', (event) => {
    if (event.key === STORAGE_KEY) appearance.set(loadAppearance());
  });
}

export function setTheme(themeId: string): void {
  appearance.update((current) => ({ ...current, themeId }));
}

/** Chooses an accent of the theme on screen. Each theme keeps its own choice. */
export function setAccent(index: number): void {
  appearance.update((current) => ({
    ...current,
    accentByTheme: { ...current.accentByTheme, [activeTheme(current).id]: index },
  }));
}

/** Saves an imported or edited theme and shows it. */
export function saveCustomTheme(theme: Theme): void {
  appearance.update((current) => {
    const customThemes = withTheme(current.customThemes, theme);
    return { ...current, themeId: theme.id, customThemes, accentByTheme: accentsOf(current.accentByTheme, customThemes) };
  });
}

/** Removes a custom theme. Where it was the one on screen, the first built-in takes its place. */
export function removeCustomTheme(themeId: string): void {
  appearance.update((current) => {
    const customThemes = current.customThemes.filter((theme) => theme.id !== themeId);
    return {
      ...current,
      themeId: current.themeId === themeId ? BUILTIN_THEMES[0].id : current.themeId,
      customThemes,
      accentByTheme: accentsOf(current.accentByTheme, customThemes),
    };
  });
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
  appearance.update((current) => defaultAppearance(current.customThemes));
}

/** A table row's height in CSS pixels: what --grid-row-height holds in tokens.css for the same two settings. */
export function gridRowHeight(textSize: TextSize, tableDensity: TableDensity): number {
  const comfortable = textSize === 'small' ? 38 : textSize === 'large' ? 50 : 44;
  return tableDensity === 'compact' ? comfortable - 6 : comfortable;
}
