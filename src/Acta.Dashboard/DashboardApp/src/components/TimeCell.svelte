<script lang="ts">
  import RelativeTime from './RelativeTime.svelte';
  let { value }: { value: string | null } = $props();
</script>

{#if value}
  <RelativeTime {value} />
{:else}
  <span class="dim">-</span>
{/if}
