<script lang="ts">
  // A step's name on its steps line, which opens the step's idempotency key in a card as a compact reference opens its
  // full value, with the copy control a reference's card has.
  import CopyButton from './CopyButton.svelte';
  import { hoverPopover } from '../lib/hoverPopover';
  let { name, idempotencyKey }: { name: string; idempotencyKey: string } = $props();
  const detailId = $props.id();
  const anchor = `--step-${detailId}`;
</script>

<button class="value-detail step-name" type="button" popovertarget={detailId} style:anchor-name={anchor} use:hoverPopover aria-label={name + '. Show idempotency key.'}><span class="mono">{name}</span></button>
<span id={detailId} popover="auto" class="technical-popover" style:position-anchor={anchor} role="note"><strong>Idempotency key</strong><br /><span class="key-line"><span class="mono">{idempotencyKey}</span><CopyButton value={idempotencyKey} label="Copy idempotency key" /></span></span>

<style>
  /* The line's names are a quieter ink, which the button keeps, so hover takes the accent there. */
  .step-name:hover:not(:disabled) .mono { color: var(--accent); }
  /* The copy glyph centres on the key, as it does on a full reference. */
  .key-line { display: inline-flex; align-items: center; gap: 6px; }
  .key-line .mono { color: var(--ink); }
  .key-line :global(.copy .ic) { top: 0; }
</style>
