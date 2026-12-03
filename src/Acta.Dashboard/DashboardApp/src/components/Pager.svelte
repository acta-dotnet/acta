<script lang="ts">
  import Icon from './Icon.svelte';
  import { displayFormatter } from '../format';
  import { PAGE_SIZES } from './grid/paging';
  let {
    page = 1,
    canPrev = false,
    hasMore = false,
    pageSize = 25,
    totalCount = null,
    visibleCount = 0,
    firstPage = true,
    hasExactCountAction = false,
    countLoading = false,
    onPrev = () => {},
    onNext = () => {},
    onExactCount = () => {},
    onPageSize = (size) => {}
  }: {
    page?: number;
    canPrev?: boolean;
    hasMore?: boolean;
    pageSize?: number;
    totalCount?: number | null;
    visibleCount?: number;
    firstPage?: boolean;
    hasExactCountAction?: boolean;
    countLoading?: boolean;
    onPrev?: () => void;
    onNext?: () => void;
    onExactCount?: () => void;
    onPageSize?: (size: number) => void;
  } = $props();
</script>

<nav class="pager" aria-label="Pagination">
  <div class="pager-steps">
    <span class="pager-pair">
      <button class="iconly" disabled={!canPrev} onclick={() => onPrev()} title="Previous page" aria-label="Previous page"><Icon name="chevron-left" /></button>
      <button class="iconly" disabled={!hasMore} onclick={() => onNext()} title="Next page" aria-label="Next page"><Icon name="chevron-right" /></button>
    </span>
    <span class="pager-page">Page {displayFormatter.number(page)}</span>
    <label>
      Page size
      <select value={String(pageSize)} onchange={(e) => onPageSize(Number(e.currentTarget.value))}>
        {#each PAGE_SIZES as size}
          <option value={String(size)}>{displayFormatter.number(size)}</option>
        {/each}
      </select>
    </label>
  </div>
  <div class="pager-shown">
    {#if totalCount !== null}
      <span>{displayFormatter.number(totalCount)} total</span>
    {:else}
      <span>
        {firstPage ? 'Showing first ' + displayFormatter.number(visibleCount) : 'Showing ' + displayFormatter.number(visibleCount) + ' on this page'}{hasMore ? ' · more available' : ''}
      </span>
      {#if hasExactCountAction}
        <button onclick={() => onExactCount()}>Calculate exact count</button>
      {:else if countLoading}
        <span role="status">Calculating exact count...</span>
      {/if}
    {/if}
  </div>
</nav>
