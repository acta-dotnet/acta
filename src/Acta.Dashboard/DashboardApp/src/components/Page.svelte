<script module lang="ts">
  import { getContext, setContext, type Snippet } from 'svelte';

  const key = Symbol('page');
  /** What a page lets its content place in its head. */
  export interface PageHead {
    setFreshness(indicator: Snippet | null): void;
  }
  export const pageHead = () => getContext<PageHead | undefined>(key);
</script>

<script lang="ts">
  let { title, actions, children }: { title: string; actions?: Snippet; children?: Snippet } = $props();

  // A list's grid owns its read, and hands the indicator of that read's freshness up to stand before the page's actions.
  let freshness: Snippet | null = $state(null);
  setContext<PageHead>(key, { setFreshness: (indicator) => (freshness = indicator) });
</script>

<div class="page-head">
  <h1>{title}</h1>
  <div class="spacer"></div>
  {#if freshness || actions}<div class="page-actions">{@render freshness?.()}{@render actions?.()}</div>{/if}
</div>
{@render children?.()}
