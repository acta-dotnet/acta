<script module lang="ts">
  export interface ActiveFilterChip {
    label: string;
    value: string;
    onRemove: () => void;
  }
</script>

<script lang="ts">
  // The filters in force on a list, as a row of its Filters drawer. Each chip removes its own filter; the page owns
  // the filter state and passes the removal callbacks. Copy link shares the exact view, as the filters live in the
  // address.
  import Icon from './Icon.svelte';

  let { chips, onClearAll }: { chips: ActiveFilterChip[]; onClearAll: () => void } = $props();

  let copied = $state(false);
  function copyLink(): void {
    navigator.clipboard
      ?.writeText(location.href)
      .then(() => {
        copied = true;
        setTimeout(() => (copied = false), 1500);
      })
      .catch(() => {});
  }
</script>

<div class="active-filters">
  {#each chips as chip}
    <button class="af-chip" onclick={() => chip.onRemove()} title={'Remove the ' + chip.label + ' filter'}>
      <span><span class="af-chip-key">{chip.label}:</span> {chip.value}</span>
      <Icon name="x" />
    </button>
  {:else}
    <span class="af-none">No filters active</span>
  {/each}
  {#if chips.length > 0}<button class="af-clear" onclick={() => onClearAll()}>Clear all</button>{/if}
  <button class="af-clear" onclick={copyLink} title="Copy a link to this view">
    <Icon name="copy" />Copy link
  </button>
  {#if copied}<span class="dim af-copied" role="status">Link copied</span>{/if}
</div>

<style>
  /* A row of its own in the drawer, under the fields a list sets there. */
  .active-filters {
    display: flex;
    flex: 1 1 100%;
    align-items: center;
    flex-wrap: wrap;
    gap: 8px;
  }
  .af-none {
    color: var(--muted);
  }
  .af-chip {
    display: inline-flex;
    align-items: center;
    gap: 6px;
    padding: 3px 6px 3px 10px;
    border: 1px solid var(--line);
    border-radius: 999px;
    background: var(--panel);
    color: var(--ink);
    font: inherit;
  }
  .af-chip:hover {
    border-color: var(--accent);
  }
  .af-chip-key {
    color: var(--muted);
  }
  .af-clear {
    padding: 3px 10px;
    background: transparent;
    color: var(--accent);
    border-color: transparent;
    font: inherit;
  }
  .af-clear:hover {
    text-decoration: underline;
  }
  .af-copied {
    font-size: var(--text-xs);
  }
</style>
