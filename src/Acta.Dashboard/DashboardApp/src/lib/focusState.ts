/**
 * Moves keyboard focus to the page's state block, which says what an action did, and answers whether the page has one.
 * The block is no tab stop: it takes focus only this way.
 */
export function focusState(): boolean {
  const state = document.querySelector<HTMLElement>('.focus-state');
  if (!state) return false;
  state.tabIndex = -1;
  state.focus();
  return true;
}
