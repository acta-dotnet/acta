import { writable } from 'svelte/store';

const STORAGE_KEY = 'acta-lineage-view-v1';

export type LineageView = 'diagram' | 'waterfall';

function load(): LineageView {
  try {
    return localStorage.getItem(STORAGE_KEY) === 'waterfall' ? 'waterfall' : 'diagram';
  } catch {
    return 'diagram';
  }
}

/** The lineage view the reader last chose, on every job page: the Diagram until they choose. */
export const lineageView = writable<LineageView>(load());

lineageView.subscribe((view) => {
  try {
    localStorage.setItem(STORAGE_KEY, view);
  } catch {
    // The in-memory choice still applies for this browser session.
  }
});
