<script lang="ts">
  import type { Snippet } from 'svelte';

  let { title, actions, children }: { title: string; actions?: Snippet; children?: Snippet } = $props();
</script>

<div class="page-head">
  <h1>{title}</h1>
  <div class="spacer"></div>
  {#if actions}<div class="page-actions">{@render actions()}</div>{/if}
</div>
{@render children?.()}
