<script lang="ts">
  // A value on one line of its row that ends in an ellipsis past its width; the whole value opens in its card.
  import { hoverPopover } from '../lib/hoverPopover';
  let { value, label }: { value: string; label: string } = $props();
  const detailId = $props.id();
  const anchor = `--value-${detailId}`;
</script>

<button class="value-detail clipped-value" type="button" popovertarget={detailId} style:anchor-name={anchor} use:hoverPopover aria-label={`${value}. Show full ${label.toLowerCase()}.`}>{value}</button>
<span id={detailId} popover="auto" class="technical-popover" style:position-anchor={anchor} role="note"><strong>{label}</strong><br />{value}</span>

<style>
  .clipped-value {
    display: inline-block;
    max-width: 32ch;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    vertical-align: bottom;
  }
</style>
