<script lang="ts">
  import type { Snippet } from 'svelte';

  // `ledger` opts a table into the shared four-column grid (identity | status-or-detail |
  // namespace | time). Panels that use it line their columns up with each other down the page
  // instead of each table sizing itself.
  // `mobileCards` turns each row into a card on a phone, where a cell's `data-label` stands for its column heading.
  let { children, ledger = false, mobileCards = false }: { children: Snippet; ledger?: boolean; mobileCards?: boolean } = $props();
</script>

<div class="table-wrap">
  <table class="data" class:ledger class:mobile-cards={mobileCards}>
    <!-- A column takes the table's face, so the time column can be sized in the digits its cells are set in. -->
    {#if ledger}<colgroup><col /><col /><col /><col class="ledger-time" /></colgroup>{/if}
    {@render children()}
  </table>
</div>
