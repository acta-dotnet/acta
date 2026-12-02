import type { ThemeId } from './themes.ts';

export type AccentId = 'emerald' | 'graphite' | 'cobalt' | 'indigo' | 'violet' | 'amber';

export const MANAGED_ACCENT_TOKENS = [
  '--accent',
  '--accent-soft',
  '--accent-solid',
  '--on-accent',
] as const;

export type AccentToken = (typeof MANAGED_ACCENT_TOKENS)[number];
export type AccentTokens = Record<AccentToken, string>;

// One row per accent and theme: the text and focus colour, its wash, a filled control and that control's text.
function tokens(accent: string, soft: string, solid: string, onAccent: string): AccentTokens {
  return { '--accent': accent, '--accent-soft': soft, '--accent-solid': solid, '--on-accent': onAccent };
}

/**
 * The curated accents, each tuned by hand for each theme. A filled control takes a deep satin tone that carries its
 * text at 4.5:1 or better, and Paper maps every accent to a warm ink with the sheet's own tone as the label, since
 * nothing on Paper is pure white. On Light, Emerald and Graphite fill with charcoal.
 */
const ACCENTS: Record<AccentId, Record<ThemeId, AccentTokens>> = {
  emerald: {
    graphite: tokens('#42cc9c', 'rgba(66, 204, 156, 0.11)', '#147558', '#f1fbf7'),
    midnight: tokens('#52d4ac', 'rgba(82, 212, 172, 0.12)', '#157a5e', '#f1fbf7'),
    light: tokens('#0d725c', 'rgba(13, 114, 92, 0.09)', '#1c2432', '#ffffff'),
    paper: tokens('#2c5b43', 'rgba(44, 91, 67, 0.09)', '#2c5b43', '#f6f2e9'),
  },
  graphite: {
    graphite: tokens('#d4d7de', 'rgba(212, 215, 222, 0.11)', '#2b2e37', '#eef0f4'),
    midnight: tokens('#cfd8e8', 'rgba(207, 216, 232, 0.11)', '#28354d', '#eef3fa'),
    light: tokens('#28303e', 'rgba(40, 48, 62, 0.08)', '#1c2432', '#ffffff'),
    paper: tokens('#3b332b', 'rgba(59, 51, 43, 0.09)', '#3b332b', '#f6f2e9'),
  },
  cobalt: {
    graphite: tokens('#68aaf7', 'rgba(104, 170, 247, 0.12)', '#1d5eb5', '#f4f8ff'),
    midnight: tokens('#74b4fb', 'rgba(116, 180, 251, 0.13)', '#1e5fb5', '#f4f8ff'),
    light: tokens('#1754a8', 'rgba(23, 84, 168, 0.09)', '#1754a8', '#ffffff'),
    paper: tokens('#2f5268', 'rgba(47, 82, 104, 0.10)', '#2f5268', '#f6f2e9'),
  },
  indigo: {
    graphite: tokens('#94a3f8', 'rgba(148, 163, 248, 0.12)', '#4352ad', '#f5f7ff'),
    midnight: tokens('#9ca9f9', 'rgba(156, 169, 249, 0.13)', '#4352ad', '#f5f7ff'),
    light: tokens('#3b49a1', 'rgba(59, 73, 161, 0.09)', '#3b49a1', '#ffffff'),
    paper: tokens('#444e69', 'rgba(68, 78, 105, 0.10)', '#444e69', '#f6f2e9'),
  },
  violet: {
    graphite: tokens('#a893eb', 'rgba(168, 147, 235, 0.12)', '#654aa8', '#f9f7ff'),
    midnight: tokens('#b4a7e8', 'rgba(180, 167, 232, 0.13)', '#654aa8', '#f9f7ff'),
    light: tokens('#61429c', 'rgba(97, 66, 156, 0.09)', '#61429c', '#ffffff'),
    paper: tokens('#5e4b78', 'rgba(94, 75, 120, 0.10)', '#5e4b78', '#f6f2e9'),
  },
  amber: {
    graphite: tokens('#eab34f', 'rgba(234, 179, 79, 0.12)', '#96610c', '#fffaf0'),
    midnight: tokens('#e6ba6c', 'rgba(230, 186, 108, 0.12)', '#94610c', '#fffaf0'),
    light: tokens('#875307', 'rgba(135, 83, 7, 0.09)', '#875307', '#ffffff'),
    paper: tokens('#7e500e', 'rgba(126, 80, 14, 0.10)', '#7e500e', '#f6f2e9'),
  },
};

export function buildAccentTokens(accent: AccentId, theme: ThemeId): AccentTokens {
  return ACCENTS[accent][theme];
}

/** The picker swatch, so what it shows is what that theme will actually render. */
export function accentSwatch(accent: AccentId, theme: ThemeId): string {
  return ACCENTS[accent][theme]['--accent'];
}

function relativeLuminance(hex: string): number {
  const value = Number.parseInt(hex.slice(1), 16);
  const channels = [
    (value >> 16) & 255,
    (value >> 8) & 255,
    value & 255,
  ].map((channel) => {
    const srgb = channel / 255;
    return srgb <= 0.03928
      ? srgb / 12.92
      : ((srgb + 0.055) / 1.055) ** 2.4;
  });

  return (
    0.2126 * channels[0]
    + 0.7152 * channels[1]
    + 0.0722 * channels[2]
  );
}

export function contrastRatio(first: string, second: string): number {
  const firstLum = relativeLuminance(first);
  const secondLum = relativeLuminance(second);
  const lighter = Math.max(firstLum, secondLum);
  const darker = Math.min(firstLum, secondLum);
  return (lighter + 0.05) / (darker + 0.05);
}
