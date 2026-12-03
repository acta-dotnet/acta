<script lang="ts">
  // A value on one line of its row that ends in an ellipsis past its width; the whole value opens in its card.
  import { hoverPopover } from '../lib/hoverPopover';
  // `width` narrows the value where its start says enough, as a build version's does before its commit hash.
  let { value, label, width }: { value: string; label: string; width?: string } = $props();
  const detailId = $props.id();
  const anchor = `--value-${detailId}`;
</script>

<button class="value-detail clipped-value" type="button" popovertarget={detailId} style:anchor-name={anchor} style:max-width={width} use:hoverPopover aria-label={`${value}. Show full ${label.toLowerCase()}.`}>{value}</button>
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
