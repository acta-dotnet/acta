import { afterEach, beforeAll, vi } from 'vitest';
import { cleanup } from '@testing-library/svelte';
import { online, resetSessionForTests } from './api.ts';
import { livePaused } from './polling.ts';

beforeAll(() => {
  // jsdom lays nothing out, so it has nowhere to scroll.
  Element.prototype.scrollIntoView ??= () => {};
  Object.defineProperty(HTMLElement.prototype, 'offsetParent', {
    configurable: true,
    get() {
      return this.parentElement;
    }
  });
});

afterEach(() => {
  cleanup();
  online.set(true);
  resetSessionForTests();
  livePaused.set(false);
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
});
