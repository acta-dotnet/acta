<script lang="ts">
  import CopyButton from './CopyButton.svelte';
  import { hoverPopover } from '../lib/hoverPopover';
  import { parseRef } from '../lib/refs';
  let { value, href = null, copy = true }: { value: string; href?: string | null; copy?: boolean } = $props();
  // A UUIDv7's first 12 digits encode the creation millisecond, so rows created together share them; only the tail
  // differs. The display shows the tag and the last 8 digits, and an address's ledger name not at all; the whole ref
  // stays in the text for a selection or a find, and in the link's name.
  const ref = $derived(parseRef(value ?? ''));
  const detailId = $props.id();
  const anchor = `--ref-${detailId}`;
</script>

{#snippet parts()}
  {#if ref}<span class="ref-head">{ref.kind}</span><span class="ref-gap">_{ref.hex.slice(0, 24)}</span><span class="ref-tail">{ref.hex.slice(24)}</span>{#if ref.ledger}<span class="ref-ledger">@{ref.ledger}</span>{/if}{:else}{value}{/if}
{/snippet}

<span class="ref-group">
{#if href}
  <a class="mono jobref" {href} title={value} aria-label={value}>{@render parts()}</a>
{:else}
  <button class="mono jobref value-detail" type="button" popovertarget={detailId} style:anchor-name={anchor} use:hoverPopover aria-label={'Show full reference ' + value}>{@render parts()}</button>
  <span id={detailId} popover="auto" class="technical-popover" style:position-anchor={anchor} role="note"><strong>Full reference</strong><br /><span class="ref-line"><span class="mono">{value}</span><CopyButton {value} label="Copy full reference" /></span></span>
{/if}
{#if copy}<span class="ref-copy"><CopyButton {value} label="Copy ref" /></span>{/if}
</span>

<style>
  /* The group, and the popover's line, sit on the text baseline as one word; inside each the copy glyph centres on
     the reference, which a baseline alignment would rest on its bottom edge, without the 1px nudge that sets an icon
     beside a button's lowercase label. */
  .ref-group, .ref-line { display: inline-flex; align-items: center; }
  .ref-line { gap: 6px; }
  .ref-group :global(.copy .ic), .ref-line :global(.copy .ic) { top: 0; }
  .jobref { white-space: nowrap; font-family: var(--mono); padding: 4px 0; margin: -4px 0; }
  /* A linked reference rests in the ink around it, as the inspectable one does, and takes the accent under the
     pointer: an id never competes with the job name or the status beside it. */
  a.jobref { color: inherit; }
  a.jobref:hover { color: var(--accent); }
  .ref-head { color: var(--muted); }
  /* The hidden digits sit behind an ellipsis one digit wide. The ellipsis is drawn, not written, so a copy or a
     screen reader gets the digits alone. */
  .ref-gap {
    display: inline-block;
    width: 1ch;
    overflow: hidden;
    vertical-align: bottom;
    color: var(--muted);
  }
  .ref-gap::before {
    content: '…';
    content: '…' / '';
    display: inline-block;
    width: 1ch;
  }
  /* An address's ledger name stays in the text as the hidden digits do, and takes no room in the label. */
  .ref-ledger {
    display: inline-block;
    width: 0;
    overflow: hidden;
    vertical-align: bottom;
  }
  /* Quiet until the row is under the pointer (or the button holds focus), so a refs column
     doesn't become a strip of glyph buttons. */
  .ref-copy { display: inline-flex; margin-left: 5px; opacity: 0; transition: opacity 0.12s ease; }
  :global(tr:hover) .ref-copy,
  .ref-group:hover .ref-copy,
  .ref-group:focus-within .ref-copy,
  .ref-copy:focus-within { opacity: 1; }
  @media (hover: none) { .ref-copy { opacity: 1; } }
</style>
