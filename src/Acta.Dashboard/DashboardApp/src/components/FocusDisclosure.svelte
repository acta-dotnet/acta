<script lang="ts">
  import type { Snippet } from 'svelte';
  import Icon from './Icon.svelte';

  let { title, hint = '', open = $bindable(false), lazy = false, id, children }: {
    title: string;
    hint?: string;
    open?: boolean;
    lazy?: boolean;
    id?: string;
    children: Snippet;
  } = $props();
</script>

<details class="focus-disclosure" {id} bind:open>
  <summary><Icon name="chevron-right" /><h2 class="disclosure-title">{title}</h2>{#if hint}<span class="disclosure-hint">{hint}</span>{/if}</summary>
  {#if !lazy || open}<div class="focus-disclosure-body">{@render children()}</div>{/if}
</details>
