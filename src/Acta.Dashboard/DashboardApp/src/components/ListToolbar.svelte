<script lang="ts">
  import type { Snippet } from 'svelte';
  import ActiveFilters, { type ActiveFilterChip } from './ActiveFilters.svelte';
  import Icon from './Icon.svelte';
  import CopyButton from './CopyButton.svelte';
  import { displayFormatter } from '../format.ts';

  // The band above a list's table: one row in two zones, the list's main choice at the start, and at the end its
  // search and the toggles of two drawers. The Filters drawer holds the lesser filters and a chip for every filter in
  // force; the other shows the list's query as SQL against the operator views. Only its toggle opens a drawer: a
  // choice made in the row, a scope picked or a filtered address moves no row of the table, and the Filters toggle
  // counts what narrows the list. Its styles are in surfaces.css, as the controls a list puts in it are the list's.
  let {
    choice,
    search,
    drawer,
    chips,
    onClearAll,
    sql = null,
    note,
    aside
  }: {
    choice?: Snippet;
    /** The one text filter a list keeps in view. It applies on Enter or on leaving the field. */
    search?: { label: string; placeholder: string; value: string; onChange: (value: string) => void; disabled?: boolean };
    /** The lesser filters, as fields of the Filters drawer. */
    drawer?: Snippet;
    /** Every filter in force, the scope among them. */
    chips: ActiveFilterChip[];
    onClearAll: () => void;
    sql?: string | null;
    note?: Snippet;
    /** What a list sets at the end of its note's line. */
    aside?: Snippet;
  } = $props();

  let drawerOpen = $state(false);
  let sqlOpen = $state(false);
</script>

<div class="list-toolbar" role="search">
  <div class="toolbar-row">
    {#if choice}<div class="toolbar-zone">{@render choice()}</div>{/if}
    <div class="toolbar-zone end">
      {#if search}
        <label class="toolbar-search">
          <Icon name="magnifying-glass" />
          <input
            aria-label={search.label}
            placeholder={search.placeholder}
            disabled={search.disabled}
            value={search.value}
            onchange={(event) => search.onChange(event.currentTarget.value.trim())} />
        </label>
      {/if}
      <button type="button" class="toolbar-toggle" class:on={drawerOpen || chips.length > 0} aria-expanded={drawerOpen} onclick={() => (drawerOpen = !drawerOpen)}>
        <Icon name="filter" />Filters{chips.length > 0 ? ' (' + displayFormatter.number(chips.length) + ')' : ''}
      </button>
      {#if sql}
        <button type="button" class="toolbar-toggle" class:on={sqlOpen} aria-expanded={sqlOpen} onclick={() => (sqlOpen = !sqlOpen)}>
          <Icon name="code" />View SQL
        </button>
      {/if}
    </div>
  </div>
  {#if note}<div class="toolbar-note"><p>{@render note()}</p>{@render aside?.()}</div>{/if}
  {#if drawerOpen}
    <div class="toolbar-drawer">
      {@render drawer?.()}
      <ActiveFilters {chips} {onClearAll} />
    </div>
  {/if}
  {#if sql && sqlOpen}
    <section class="sql-drawer" aria-label="Operator view SQL">
      <div class="sql-drawer-head">
        <span>These filters as SQL against the operator views</span>
        <span class="sql-drawer-actions">
          <CopyButton value={sql} label="Copy SQL" showLabel={true} />
          <button type="button" class="iconly" title="Close" aria-label="Close SQL" onclick={() => (sqlOpen = false)}><Icon name="x" /></button>
        </span>
      </div>
      <pre>{sql}</pre>
    </section>
  {/if}
</div>
