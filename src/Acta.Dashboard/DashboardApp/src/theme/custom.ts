import { BUILTIN_THEMES, SCHEME_DEFAULTS, THEME_COLORS, type Theme, type ThemeAccent, type ThemeColor } from './themes.ts';

export const MAX_CUSTOM_THEMES = 16;
const MAX_ACCENTS = 6;
const MAX_NAME_LENGTH = 32;
const MAX_ACCENT_NAME_LENGTH = 24;
/** What WCAG AA asks of text against its ground. */
const READABLE = 4.5;

// Names are told apart as a Slovenian reader sorts them: case does not count, a number counts by its value, and č is a
// letter of its own.
const collator = new Intl.Collator('sl', { sensitivity: 'base', numeric: true });
const sameName = (first: string, second: string): boolean => collator.compare(first, second) === 0;

export function compareThemeNames(first: Theme, second: Theme): number {
  return collator.compare(first.name, second.name);
}

function luminance(color: string): number {
  const value = Number.parseInt(color.slice(1), 16);
  const [red, green, blue] = [value >> 16, (value >> 8) & 255, value & 255].map((channel) => {
    const srgb = channel / 255;
    return srgb <= 0.04045 ? srgb / 12.92 : ((srgb + 0.055) / 1.055) ** 2.4;
  });
  return 0.2126 * red + 0.7152 * green + 0.0722 * blue;
}

/** The WCAG contrast ratio of two #rrggbb colours. */
export function contrastRatio(first: string, second: string): number {
  const [darker, lighter] = [luminance(first), luminance(second)].sort((a, b) => a - b);
  return (lighter + 0.05) / (darker + 0.05);
}

/** A base decides its theme's scheme: what a file says about it is not read. */
function schemeOf(color: string): Theme['scheme'] {
  return luminance(color) < 0.18 ? 'dark' : 'light';
}

function hex(value: unknown, field: string): string {
  const text = typeof value === 'string' ? value.trim().toLowerCase() : '';
  if (/^#[0-9a-f]{6}$/.test(text)) return text;
  if (/^#[0-9a-f]{3}$/.test(text)) return `#${text[1]}${text[1]}${text[2]}${text[2]}${text[3]}${text[3]}`;
  throw new Error(`"${field}" must be a hex color such as #1c212b.`);
}

/** A name's first characters, whole: a cut by code unit could halve an emoji. */
function clip(text: string, length: number): string {
  return [...text.trim()].slice(0, length).join('').trim();
}

/** A name with a number after it, cut so the number fits: a name cut after it would be the name it started as. */
function numbered(name: string, number: number): string {
  return `${clip(name, MAX_NAME_LENGTH - ` ${number}`.length)} ${number}`;
}

function readAccent(value: unknown, field: string, scheme: Theme['scheme']): ThemeAccent {
  if (typeof value === 'string') {
    const color = hex(value, field);
    return { name: color, color };
  }
  if (typeof value !== 'object' || value === null) {
    throw new Error(`"${field}" must be a hex color, or an object with a "color".`);
  }

  const source = value as Record<string, unknown>;
  const color = hex(source.color, `${field}.color`);
  const cta = source.cta === undefined ? undefined : hex(source.cta, `${field}.cta`);
  const ctaInk = source.ctaInk === undefined ? undefined : hex(source.ctaInk, `${field}.ctaInk`);
  const name = (typeof source.name === 'string' && clip(source.name, MAX_ACCENT_NAME_LENGTH)) || color;
  // A fill keeps a label colour of its own where the pair reads. Alone, it has to carry the label tokens.css gives it.
  if (cta && ctaInk && contrastRatio(ctaInk, cta) >= READABLE) return { name, color, cta, ctaInk };
  if (cta && contrastRatio(SCHEME_DEFAULTS[scheme].ctaInk, cta) >= READABLE) return { name, color, cta };
  return { name, color };
}

/**
 * A theme's fields as a file or a browser's storage holds them. A colour that is not a hex colour stops the read with
 * what the editor shows. An optional colour that would not read on the theme is left out, and tokens.css derives it.
 */
function readFields(value: unknown): Omit<Theme, 'id'> {
  if (typeof value !== 'object' || value === null || Array.isArray(value)) {
    throw new Error('A theme is one JSON object.');
  }

  const source = value as Record<string, unknown>;
  const name = typeof source.name === 'string' ? clip(source.name, MAX_NAME_LENGTH) : '';
  if (!name) throw new Error('Give the theme a "name".');

  const base = hex(source.base, 'base');
  const scheme = schemeOf(base);
  const listed = Array.isArray(source.accents) && source.accents.length > 0;
  if (!listed && source.accent === undefined) {
    throw new Error(`Give the theme an "accent", or up to ${MAX_ACCENTS} "accents".`);
  }
  const accents = listed
    ? (source.accents as unknown[]).slice(0, MAX_ACCENTS).map((accent, index) => readAccent(accent, `accents[${index}]`, scheme))
    : [readAccent(source.accent, 'accent', scheme)];

  const colors: Partial<Record<ThemeColor, string>> = {};
  for (const key of Object.keys(THEME_COLORS) as ThemeColor[]) {
    if (source[key] !== undefined) colors[key] = hex(source[key], key);
  }

  const inScheme = (color: string | undefined): string | undefined =>
    color !== undefined && schemeOf(color) === scheme ? color : undefined;
  const readable = (color: string | undefined, ...grounds: string[]): string | undefined =>
    color !== undefined && grounds.every((ground) => contrastRatio(color, ground) >= READABLE) ? color : undefined;

  const surface = inScheme(colors.surface);
  const plane = surface ?? base;
  const ink = readable(colors.ink, base, plane);
  const bad = readable(colors.bad, plane);
  // A trouble tint has to carry the row's text and the failed status beside it.
  const defaults = SCHEME_DEFAULTS[scheme];
  const badBg = colors.badBg !== undefined && readable(ink ?? defaults.ink, colors.badBg) && readable(bad ?? defaults.bad, colors.badBg)
    ? colors.badBg
    : undefined;

  const fields: Omit<Theme, 'id'> = {
    name,
    scheme,
    base,
    accents,
    radius: typeof source.radius === 'number' && Number.isFinite(source.radius)
      ? Math.max(0, Math.min(16, Math.round(source.radius)))
      : undefined,
    font: source.font === 'serif' ? 'serif' : undefined,
    ink,
    surface,
    sidebar: inScheme(colors.sidebar),
    ok: readable(colors.ok, plane),
    warn: readable(colors.warn, plane),
    bad,
    badBg,
    run: readable(colors.run, plane),
    held: readable(colors.held, plane),
    custom: true,
  };
  // A field the theme does not carry is absent, as in a built-in theme, not present and undefined.
  return Object.fromEntries(Object.entries(fields).filter(([, field]) => field !== undefined)) as Omit<Theme, 'id'>;
}

/**
 * The editor's JSON as a custom theme: a new one, or the one under edit, which keeps its id whatever it is renamed to.
 * A name a built-in theme has takes a number after it. A name another custom theme has takes that theme's place.
 * Throws what the editor shows.
 */
export function importTheme(json: string, customThemes: readonly Theme[], editingId?: string): Theme {
  let parsed: unknown;
  try {
    parsed = JSON.parse(json);
  } catch (error) {
    throw new Error(`Not valid JSON. ${(error as Error).message}`);
  }

  const fields = readFields(parsed);
  const others = customThemes.filter((theme) => theme.id !== editingId);
  const taken = (candidate: string): boolean =>
    [...BUILTIN_THEMES, ...others].some((theme) => sameName(theme.name, candidate));
  let name = fields.name;
  if (BUILTIN_THEMES.some((theme) => sameName(theme.name, name))) {
    for (let number = 2; taken(name); number++) name = numbered(fields.name, number);
  }

  const replaced = others.find((theme) => sameName(theme.name, name));
  if (editingId === undefined && !replaced && customThemes.length >= MAX_CUSTOM_THEMES) {
    throw new Error(`${MAX_CUSTOM_THEMES} custom themes is the most a browser keeps. Remove one first.`);
  }

  let id = editingId ?? replaced?.id;
  for (let number = 1; id === undefined; number++) {
    if (!customThemes.some((theme) => theme.id === `custom-${number}`)) id = `custom-${number}`;
  }
  return { ...fields, id, name };
}

/** The custom themes with `theme` saved among them, in place of the one with its id and of one with its name. */
export function withTheme(customThemes: readonly Theme[], theme: Theme): Theme[] {
  return [...customThemes.filter((other) => other.id !== theme.id && !sameName(other.name, theme.name)), theme];
}

/** The custom themes a browser stored, each read by the rules an import passes. One that fails them is left out. */
export function storedThemes(value: unknown): Theme[] {
  const themes: Theme[] = [];
  for (const stored of Array.isArray(value) ? value : []) {
    try {
      const fields = readFields(stored);
      const { id } = stored as { id?: unknown };
      if (typeof id === 'string' && /^custom-[1-9]\d*$/.test(id) && themes.length < MAX_CUSTOM_THEMES && !themes.some((theme) => theme.id === id)) {
        themes.push({ ...fields, id });
      }
    } catch {
      // A stored theme that cannot be read is not listed, and says nothing.
    }
  }
  return themes;
}

/** A theme as the JSON an import reads back as the same theme. The scheme is left out: an import derives it. */
export function exportTheme(theme: Theme): string {
  return JSON.stringify(
    {
      name: theme.name,
      font: theme.font,
      radius: theme.radius,
      base: theme.base,
      surface: theme.surface,
      sidebar: theme.sidebar,
      ink: theme.ink,
      ok: theme.ok,
      warn: theme.warn,
      bad: theme.bad,
      badBg: theme.badBg,
      run: theme.run,
      held: theme.held,
      // An accent that is its colour and nothing more is written as the colour alone.
      accents: theme.accents.map((accent) => (accent.name === accent.color && !accent.cta ? accent.color : accent)),
    },
    null,
    2,
  );
}

/** The JSON a new theme starts from: the theme on screen, under a name no theme has yet. */
export function draftTheme(theme: Theme, customThemes: readonly Theme[]): string {
  const stem = theme.name.replace(/\s+\d+$/, '');
  let name = theme.name;
  for (let number = 2; [...BUILTIN_THEMES, ...customThemes].some((other) => sameName(other.name, name)); number++) {
    name = numbered(stem, number);
  }
  return exportTheme({ ...theme, name });
}
