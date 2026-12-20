<script lang="ts">
  import type { Snippet } from 'svelte';
  import Icon from './Icon.svelte';
  let { children }: { children: Snippet } = $props();
  let menu: HTMLDetailsElement | undefined = $state();
  // The control last pressed in the menu, and the one whose confirmation was then answered. A page renders that
  // confirmation inside the menu or at the page root, so the dialog is asked first.
  let pressed: Element | null = null;
  let answered: Element | null = null;
  function press(event: MouseEvent): void {
    if (!(event.target instanceof Element)) return;
    if (event.target.closest('[role="dialog"]')) answered = pressed;
    else if (menu?.contains(event.target)) {
      pressed = event.target.closest('button, a');
      answered = null;
    }
  }
  // A confirmed action that changes the state can take its own control out of the menu. The page then shows what
  // replaced it beside the state, under an open menu that has nothing left to return focus to: the menu closes, and
  // focus moves to the state, which says what the action did. A control that opens a form in its own place stays.
  $effect(() => {
    if (!menu) return;
    const gone = new MutationObserver(() => {
      if (!menu?.open || !answered || answered.isConnected) return;
      answered = null;
      menu.open = false;
      const state = document.querySelector<HTMLElement>('.focus-state');
      if (state) state.tabIndex = -1;
      (state ?? menu.querySelector<HTMLElement>('summary'))?.focus();
    });
    gone.observe(menu, { childList: true, subtree: true });
    return () => gone.disconnect();
  });
  // A confirmation a menu action opened may render at the page root; working in it is not leaving the menu, and
  // the menu must stay open so the dialog can return focus to the action that opened it.
  function dismiss(event: PointerEvent): void {
    if (!menu?.open || !(event.target instanceof Element) || menu.contains(event.target)) return;
    if (event.target.closest('[role="dialog"], .confirm-overlay')) return;
    menu.open = false;
  }
  function escape(event: KeyboardEvent): void {
    if (event.key !== 'Escape' || !menu?.open || document.querySelector(':popover-open')) return;
    menu.open = false;
    menu.querySelector('summary')?.focus();
  }
</script>

<svelte:window onpointerdown={dismiss} onkeydown={escape} onclickcapture={press} />

<details class="detail-actions" bind:this={menu}>
  <summary aria-label="Actions">Actions<Icon name="chevron-right" /></summary>
  <div class="detail-action-content">{@render children()}</div>
</details>
