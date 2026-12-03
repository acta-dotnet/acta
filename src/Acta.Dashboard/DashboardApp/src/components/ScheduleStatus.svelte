<script lang="ts">
  let { status }: { status: string } = $props();
</script>

{#if status === 'paused'}
  <span class="badge held">paused</span>
{:else if status === 'orphaned'}
  <span class="badge" title="The declaration was removed from the catalog.">orphaned</span>
{:else}
  <span class="badge ok">{status}</span>
{/if}
