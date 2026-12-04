<script lang="ts">
  import { createQueries } from '@tanstack/svelte-query';
  import { ledgers, pageLedger } from '../ledger.ts';
  import { ledgerFault } from '../lib/ledgerFault.ts';
  import { ledgerCapabilitiesQuery } from '../query';
  import { onLedger, routes } from '../routes.ts';
  import Dropdown from './Dropdown.svelte';
  import Icon from './Icon.svelte';

  // The ledgers the host lists, by name, with each one's state beside it. Picking one opens `target` on it, which
  // loads the page again there. On a screen about all of them (`all`) none is the picked one. A ledger is asked for
  // its state only once the list is open: a ledger that is down costs the page nothing until someone looks.
  let { target, all = false }: { target: string; all?: boolean } = $props();

  let asked = $state(false);
  const states = createQueries(() => ({
    queries: ledgers().map((item) => ({ ...ledgerCapabilitiesQuery(item.ledgerName ?? ''), enabled: asked }))
  }));

  let options = $derived(
    ledgers().map((item, index) => {
      const fault = states[index].isError ? ledgerFault(states[index].error) : null;
      const name = item.ledgerName ?? '';
      return { value: name, label: name, note: fault?.word ?? (item.isHome ? 'This host' : ''), tone: fault?.tone };
    })
  );
</script>

<Dropdown
  {options}
  value={all ? '' : (pageLedger() ?? '')}
  placeholder="All ledgers"
  label="Ledger"
  onopen={() => {
    // Each opening asks again a ledger that was in trouble at the last one.
    for (const state of states) if (state.isError) void state.refetch();
    asked = true;
  }}
  onchange={(name) => (location.hash = onLedger(target, name).slice(1))}>
  {#snippet footer()}
    <a class="all-ledgers" href={routes.global()}><Icon name="globe" />Global overview</a>
  {/snippet}
</Dropdown>

<style>
  .all-ledgers { display: inline-flex; align-items: center; gap: 7px; color: var(--muted); font-size: var(--text-sm); }
  .all-ledgers:hover { color: var(--ink); text-decoration: none; }
</style>
