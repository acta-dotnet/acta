/** One accent of a theme. A filled control takes its fill from `color`, unless the accent names a fill of its own. */
export interface ThemeAccent {
  readonly name: string;
  readonly color: string;
  readonly cta?: string;
  readonly ctaInk?: string;
}

/**
 * A theme is data. tokens.css derives every colour of the dashboard from `base` and the chosen accent, and takes an
 * optional field in place of what it would derive.
 */
export interface Theme {
  readonly id: string;
  readonly name: string;
  readonly scheme: 'dark' | 'light';
  readonly base: string;
  readonly accents: readonly ThemeAccent[];
  readonly radius?: number;
  readonly font?: 'sans' | 'serif';
  readonly ink?: string;
  readonly surface?: string;
  readonly sidebar?: string;
  readonly ok?: string;
  readonly warn?: string;
  readonly bad?: string;
  readonly badBg?: string;
  readonly run?: string;
  readonly held?: string;
  readonly custom?: boolean;
}

/** A theme's optional colours, each with the tokens.css input that carries it. */
export const THEME_COLORS = {
  ink: '--t-ink',
  surface: '--t-surface',
  sidebar: '--t-sidebar',
  ok: '--t-ok',
  warn: '--t-warn',
  bad: '--t-bad',
  badBg: '--t-bad-bg',
  run: '--t-run',
  held: '--t-held',
} as const;

export type ThemeColor = keyof typeof THEME_COLORS;

/** What tokens.css gives a theme for a colour it does not name, as far as the import rules and the picker read them. */
export const SCHEME_DEFAULTS = {
  dark: { ink: '#e5e7ec', bad: '#ed756e', ctaInk: '#f4f7f9' },
  light: { ink: '#172031', bad: '#921a1f', ctaInk: '#fafaf8' },
} as const;

/** Three dark themes, then three light ones in the same order. The first is what a page with no usable choice shows. */
export const BUILTIN_THEMES = [
  {
    id: 'crna-prst', name: 'Črna prst', scheme: 'dark', radius: 8,
    base: '#111216', surface: '#17181d', sidebar: '#09090c', ink: '#e5e7ec',
    accents: [
      { name: 'Steel', color: '#cfd4de', cta: '#cfd4de', ctaInk: '#111216' },
      { name: 'Cobalt', color: '#5eb4f6' },
      { name: 'Indigo', color: '#8f9cf7' },
      { name: 'Violet', color: '#be92ea' },
      { name: 'Amber', color: '#e5b152' },
    ],
  },
  {
    id: 'jadran', name: 'Jadran', scheme: 'dark', radius: 8,
    base: '#0d172a', surface: '#15233d', sidebar: '#070e1c', ink: '#e4ecf7',
    accents: [
      { name: 'Cobalt', color: '#5eb8f8' },
      { name: 'Indigo', color: '#8e9ef8' },
      { name: 'Steel', color: '#cfd8e8', cta: '#cfd8e8', ctaInk: '#0d172a' },
      { name: 'Violet', color: '#be98ee' },
      { name: 'Amber', color: '#e6b662' },
    ],
  },
  {
    id: 'korita', name: 'Korita', scheme: 'dark', radius: 8,
    base: '#061618', surface: '#06272a', sidebar: '#010f11', ink: '#e0eeec',
    ok: '#3ad4be',
    accents: [
      { name: 'Turquoise', color: '#3ad4be' },
      { name: 'Emerald', color: '#6fda75' },
      { name: 'Steel', color: '#cdd8d7', cta: '#cdd8d7', ctaInk: '#061618' },
    ],
  },
  {
    id: 'triglav', name: 'Triglav', scheme: 'light', radius: 8,
    base: '#ffffff', surface: '#ffffff', sidebar: '#f4f6f9', ink: '#172031',
    accents: [
      { name: 'Charcoal', color: '#1c2432' },
      { name: 'Cobalt', color: '#0d63a8' },
      { name: 'Indigo', color: '#3f49a6' },
      { name: 'Violet', color: '#733e99' },
      { name: 'Amber', color: '#8a5207' },
    ],
  },
  {
    id: 'kras', name: 'Kras', scheme: 'light', font: 'serif', radius: 6,
    base: '#f4eee2', surface: '#f8f3e9', sidebar: '#e7dfd0', ink: '#2c241c',
    ok: '#2c5b43', warn: '#825d00', bad: '#751b1c', badBg: '#ecd6d2', run: '#27668e', held: '#52356f',
    accents: [
      { name: 'Umber', color: '#3b332b' },
      { name: 'Ochre', color: '#7e500e' },
      { name: 'Petrol', color: '#2b5570' },
      { name: 'Plum', color: '#674675' },
    ],
  },
  {
    id: 'soca', name: 'Soča', scheme: 'light', radius: 8,
    base: '#e7f6f2', surface: '#f5fcfa', sidebar: '#d6ece6', ink: '#142626',
    ok: '#007067',
    accents: [
      { name: 'Turquoise', color: '#007067' },
      { name: 'Emerald', color: '#226c2d' },
      { name: 'Charcoal', color: '#283838' },
    ],
  },
] as const satisfies readonly Theme[];
