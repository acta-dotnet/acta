export type ThemeId = 'graphite' | 'midnight' | 'light' | 'paper';

export type StatusId = 'ok' | 'warn' | 'bad' | 'held' | 'run';

interface StatusColors {
  foreground: string;
  onFill: string;
}

interface ThemeMetadata {
  label: string;
  description: string;
  scheme: 'dark' | 'light';
  background: string;
  panel: string;
  panelSubtle: string;
  sidebar: string;
  ink: string;
  muted: string;
  status: Record<StatusId, StatusColors>;
  preview: {
    background: string;
    border: string;
    sidebar: string;
    content: string;
  };
}

/**
 * Canonical color metadata used whenever TypeScript needs to reason about a theme. The matching CSS
 * blocks remain complete so the dashboard has safe colors before its JavaScript module executes.
 */
export const THEME_METADATA: Record<ThemeId, ThemeMetadata> = {
  graphite: {
    label: 'Graphite',
    description: 'Carbon dark',
    scheme: 'dark',
    background: '#111216',
    panel: '#16181d',
    panelSubtle: '#1c1e24',
    sidebar: '#0a0b0d',
    ink: '#e5e7ec',
    muted: '#989ea9',
    status: {
      ok: { foreground: '#42cc9c', onFill: '#0a0a0a' },
      warn: { foreground: '#eab34f', onFill: '#0a0a0a' },
      bad: { foreground: '#f2837f', onFill: '#0a0a0a' },
      held: { foreground: '#b19eea', onFill: '#0a0a0a' },
      run: { foreground: '#7abae6', onFill: '#0a0a0a' },
    },
    preview: { background: '#111216', border: '#262932', sidebar: '#0a0b0d', content: '#16181d' },
  },
  midnight: {
    label: 'Midnight',
    description: 'Slate dark',
    scheme: 'dark',
    background: '#0f1624',
    panel: '#141d2f',
    panelSubtle: '#192439',
    sidebar: '#090e18',
    ink: '#e4eaf3',
    muted: '#95a5bd',
    status: {
      ok: { foreground: '#52d4ac', onFill: '#0a0a0a' },
      warn: { foreground: '#e6ba6c', onFill: '#0a0a0a' },
      bad: { foreground: '#f28d88', onFill: '#0a0a0a' },
      held: { foreground: '#b8a8ed', onFill: '#0a0a0a' },
      run: { foreground: '#79bee8', onFill: '#0a0a0a' },
    },
    preview: { background: '#0f1624', border: '#1d2940', sidebar: '#090e18', content: '#141d2f' },
  },
  light: {
    label: 'Light',
    description: 'Daylight',
    scheme: 'light',
    background: '#ffffff',
    panel: '#ffffff',
    panelSubtle: '#f6f8fb',
    sidebar: '#eff2f6',
    ink: '#172031',
    muted: '#536075',
    status: {
      ok: { foreground: '#136d4e', onFill: '#ffffff' },
      warn: { foreground: '#875307', onFill: '#ffffff' },
      bad: { foreground: '#b3302c', onFill: '#ffffff' },
      held: { foreground: '#61429c', onFill: '#ffffff' },
      run: { foreground: '#1b6290', onFill: '#ffffff' },
    },
    preview: { background: '#ffffff', border: '#e2e7f0', sidebar: '#eff2f6', content: '#ffffff' },
  },
  paper: {
    label: 'Paper',
    description: 'Archival',
    scheme: 'light',
    background: '#f4eee2',
    panel: '#f8f3e9',
    panelSubtle: '#ede6d7',
    sidebar: '#e7dfd0',
    ink: '#2c241c',
    muted: '#625649',
    status: {
      ok: { foreground: '#2c5b43', onFill: '#f8f3e9' },
      warn: { foreground: '#7e500e', onFill: '#f8f3e9' },
      bad: { foreground: '#9e352a', onFill: '#f8f3e9' },
      held: { foreground: '#5e4b78', onFill: '#f8f3e9' },
      run: { foreground: '#2c5573', onFill: '#f8f3e9' },
    },
    preview: { background: '#f4eee2', border: '#dfd6c4', sidebar: '#e7dfd0', content: '#f8f3e9' },
  },
};

export const THEMES: ReadonlyArray<{
  id: ThemeId;
  label: string;
  description: string;
  preview: ThemeMetadata['preview'];
}> = (Object.entries(THEME_METADATA) as Array<[ThemeId, ThemeMetadata]>).map(
  ([id, theme]) => ({
    id,
    label: theme.label,
    description: theme.description,
    preview: theme.preview,
  }),
);
